using System.Diagnostics;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;

namespace PdfStudio.Core.Rendering;

public enum RenderPriority
{
    /// <summary>On screen now (page or tile). Enters PDFium ahead of everything else.</summary>
    Visible = 0,
    /// <summary>Thumbnails currently on screen.</summary>
    VisibleThumbnail = 1,
    /// <summary>Pages just outside the viewport (scroll direction first).</summary>
    Prefetch = 2,
    /// <summary>Thumbnails just outside the viewport.</summary>
    PrefetchThumbnail = 3,
}

/// <summary>Identity of a rendered bitmap: page + appearance version + geometry. Equal keys = identical pixels.</summary>
public readonly record struct RenderKey(long DocId, long PageKey, int Version, int FullWidth, int FullHeight, int X, int Y, int Width, int Height, int Flags)
{
    public long ByteCost => (long)Width * Height * 4;
    public bool IsWholePage => X == 0 && Y == 0 && Width == FullWidth && Height == FullHeight;
}

public sealed class RenderRequest
{
    public required RenderKey Key { get; init; }
    public required PdfDocument Document { get; init; }
    public RenderPriority Priority { get; set; }
    /// <summary>Within a priority, lower runs first (e.g. distance from the viewport centre).</summary>
    public double Order { get; set; }
    /// <summary>Who asked (a view); lets a view cancel all of its stale requests at once.</summary>
    public object? Owner { get; init; }
    public RenderOptions Options { get; init; } = RenderOptions.Display;
    /// <summary>Runs on the render thread with the result (null if cancelled/failed). Must take ownership of the buffer.</summary>
    public required Action<RenderRequest, PixelBuffer?> Completed { get; init; }
    internal CancellationTokenSource Cts { get; } = new();
    public bool IsCancelled => Cts.IsCancellationRequested;
    public void Cancel() { try { Cts.Cancel(); } catch (ObjectDisposedException) { } }
}

/// <summary>
/// One dedicated render thread fed by a priority queue. PDFium is single-threaded, so more render threads would only
/// contend on the gate; instead every request is ordered (visible first, nearest first), duplicate requests are
/// merged, stale ones are cancelled — including mid-render via PDFium's progressive renderer — and the thread
/// enters the gate with Interactive/Prefetch priority so background jobs never delay what is on screen.
/// </summary>
public sealed class RenderScheduler : IDisposable
{
    private readonly object _lock = new();
    private readonly List<RenderRequest> _queue = new();
    private readonly Dictionary<RenderKey, RenderRequest> _pending = new();
    private readonly Thread _thread;
    private readonly AutoResetEvent _signal = new(false);
    private volatile bool _stop;
    private RenderRequest? _running;

    public RenderStats Stats { get; } = new();

    /// <summary>Converts a finished PDFium buffer into the platform image (WPF BitmapSource) on the render thread.</summary>
    public static RenderScheduler Shared { get; } = new();

    public RenderScheduler()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "PDF render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public int QueueLength { get { lock (_lock) return _queue.Count; } }

    /// <summary>Queues a request (or updates priority of an identical pending one). Returns the live request.</summary>
    public RenderRequest Enqueue(RenderRequest r)
    {
        lock (_lock)
        {
            if (_pending.TryGetValue(r.Key, out var existing) && !existing.IsCancelled)
            {
                if (r.Priority < existing.Priority || (r.Priority == existing.Priority && r.Order < existing.Order))
                { existing.Priority = r.Priority; existing.Order = r.Order; }
                return existing;
            }
            _pending[r.Key] = r;
            _queue.Add(r);
        }
        _signal.Set();
        return r;
    }

    public bool IsPending(RenderKey key) { lock (_lock) return _pending.TryGetValue(key, out var r) && !r.IsCancelled; }

    /// <summary>Cancels every queued/running request from <paramref name="owner"/> that <paramref name="keep"/> rejects.</summary>
    public void CancelStale(object owner, Func<RenderRequest, bool> keep)
    {
        lock (_lock)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                var r = _queue[i];
                if (r.Owner == owner && !keep(r)) { r.Cancel(); _queue.RemoveAt(i); _pending.Remove(r.Key); }
            }
            if (_running != null && _running.Owner == owner && !keep(_running)) _running.Cancel();
        }
    }

    public void CancelAll(object owner) => CancelStale(owner, _ => false);

    public void CancelDocument(PdfDocument doc)
    {
        lock (_lock)
        {
            foreach (var r in _queue.Where(r => r.Document == doc).ToList()) { r.Cancel(); _queue.Remove(r); _pending.Remove(r.Key); }
            if (_running?.Document == doc) _running.Cancel();
        }
    }

    private RenderRequest? Dequeue()
    {
        lock (_lock)
        {
            int best = -1;
            for (int i = 0; i < _queue.Count; i++)
            {
                var r = _queue[i];
                if (best < 0 || r.Priority < _queue[best].Priority || (r.Priority == _queue[best].Priority && r.Order < _queue[best].Order)) best = i;
            }
            if (best < 0) return null;
            var req = _queue[best];
            _queue.RemoveAt(best);
            _running = req;
            return req;
        }
    }

    private void Loop()
    {
        while (!_stop)
        {
            var r = Dequeue();
            if (r == null) { _signal.WaitOne(250); continue; }
            PixelBuffer? buf = null;
            try
            {
                if (!r.IsCancelled && !r.Document.IsDisposed)
                {
                    int index = r.Document.IndexOf(r.Key.PageKey);
                    var page = index >= 0 ? r.Document.GetPage(index) : null;
                    if (page != null && page.Version == r.Key.Version)
                    {
                        var gp = r.Priority == RenderPriority.Visible ? GatePriority.Interactive : GatePriority.Prefetch;
                        long t0 = Stopwatch.GetTimestamp();
                        buf = r.Document.Render(index, r.Key.FullWidth, r.Key.FullHeight, r.Key.X, r.Key.Y, r.Key.Width, r.Key.Height,
                            r.Options, gp, r.Cts.Token);
                        if (buf != null) Stats.Record(r.Priority, Stopwatch.GetElapsedTime(t0), r.Key.ByteCost);
                        else Stats.Cancelled++;
                    }
                }
                else Stats.Cancelled++;
            }
            catch (Exception ex) { Stats.Failed++; Stats.LastError = ex.Message; buf?.Dispose(); buf = null; }
            finally
            {
                lock (_lock) { _running = null; if (_pending.TryGetValue(r.Key, out var p) && p == r) _pending.Remove(r.Key); }
            }
            try { r.Completed(r, r.IsCancelled ? Discard(buf) : buf); }
            catch { buf?.Dispose(); }
            r.Cts.Dispose();
        }
    }

    private static PixelBuffer? Discard(PixelBuffer? b) { b?.Dispose(); return null; }

    public void Dispose()
    {
        _stop = true;
        _signal.Set();
        _thread.Join(1000);
    }
}

/// <summary>Render timings for the benchmark/diagnostics overlay.</summary>
public sealed class RenderStats
{
    private readonly object _lock = new();
    private readonly List<double>[] _ms = { new(), new(), new(), new() };
    public long Cancelled;
    public long Failed;
    public string? LastError;
    public long BytesRendered;

    internal void Record(RenderPriority p, TimeSpan t, long bytes)
    {
        lock (_lock)
        {
            var l = _ms[(int)p];
            if (l.Count > 4000) l.RemoveRange(0, 2000);
            l.Add(t.TotalMilliseconds);
            BytesRendered += bytes;
        }
    }

    public (int count, double median, double p95, double max) Summary(RenderPriority p)
    {
        lock (_lock)
        {
            var l = _ms[(int)p].OrderBy(x => x).ToArray();
            if (l.Length == 0) return (0, 0, 0, 0);
            return (l.Length, l[l.Length / 2], l[Math.Min(l.Length - 1, (int)(l.Length * 0.95))], l[^1]);
        }
    }
}
