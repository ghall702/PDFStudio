using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Rendering;

namespace PdfStudio.Services;

/// <summary>
/// One render pipeline for the whole app: a priority scheduler, a page-bitmap cache and a thumbnail cache (both
/// byte-budgeted and adaptive). Views ask for keys; results arrive as frozen bitmaps and a coalesced callback on
/// the UI thread. Idle documents have PDFium's retained data recycled.
/// </summary>
public sealed class RenderHub
{
    public RenderScheduler Scheduler { get; } = new();
    public BitmapCache<BitmapSource> Pages { get; } = new(() => MemoryBudget.PageCacheBytes);
    public BitmapCache<BitmapSource> Thumbnails { get; } = new(() => MemoryBudget.ThumbnailCacheBytes);
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _idle;
    private readonly HashSet<PdfDocument> _documents = new();
    private DateTime _lastActivity = DateTime.UtcNow;

    public RenderHub(Dispatcher ui)
    {
        _ui = ui;
        MemoryBudget.StartMonitoring();
        MemoryBudget.PressureChanged += high =>
        {
            if (!high) return;
            Pages.Trim(MemoryBudget.PageCacheBytes);
            Thumbnails.Trim(MemoryBudget.ThumbnailCacheBytes);
            foreach (var d in Documents) { d.MaybeRecycle(0); d.ReleasePageCache(); }
        };
        // Housekeeping when idle (no renders for 3 s): give PDFium's retained file data back.
        _idle = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.ApplicationIdle, (_, _) => Housekeep(), ui);
        _idle.Start();
    }

    private IReadOnlyList<PdfDocument> Documents { get { lock (_documents) return _documents.ToList(); } }
    public void Register(PdfDocument d) { lock (_documents) _documents.Add(d); }
    public void Unregister(PdfDocument d)
    {
        lock (_documents) _documents.Remove(d);
        Scheduler.CancelDocument(d);
        Pages.RemoveDocument(d.Id);
        Thumbnails.RemoveDocument(d.Id);
    }

    private void Housekeep()
    {
        if (Scheduler.QueueLength > 0) { _lastActivity = DateTime.UtcNow; return; }
        if (DateTime.UtcNow - _lastActivity < TimeSpan.FromSeconds(3)) return;
        foreach (var d in Documents)
            Task.Run(() => { try { d.MaybeRecycle(MemoryBudget.PdfiumRetainedBytes); } catch { } });
    }

    /// <summary>Requests a render; <paramref name="onReady"/> runs on the UI thread (coalesced per owner) when it lands.</summary>
    public void Request(PdfDocument doc, RenderKey key, RenderPriority priority, double order, object owner, bool thumbnail, Action onReady)
    {
        var cache = thumbnail ? Thumbnails : Pages;
        if (cache.Contains(key)) return;
        _lastActivity = DateTime.UtcNow;
        Scheduler.Enqueue(new RenderRequest
        {
            Key = key, Document = doc, Priority = priority, Order = order, Owner = owner,
            Options = thumbnail ? RenderOptions.Thumbnail : RenderOptions.Display,
            Completed = (req, buf) =>
            {
                if (buf == null) return;
                var bmp = WpfBitmaps.FromBuffer(buf);
                cache.Add(req.Key, bmp, WpfBitmaps.Cost(bmp));
                Coalesce(owner, onReady);
            },
        });
    }

    private readonly HashSet<object> _pendingNotify = new();
    private void Coalesce(object owner, Action onReady)
    {
        lock (_pendingNotify) if (!_pendingNotify.Add(owner)) return;
        _ui.BeginInvoke(DispatcherPriority.Render, () =>
        {
            lock (_pendingNotify) _pendingNotify.Remove(owner);
            onReady();
        });
    }

    public void CancelStale(object owner, ISet<RenderKey> wanted) => Scheduler.CancelStale(owner, r => wanted.Contains(r.Key));
    public void CancelAll(object owner) => Scheduler.CancelAll(owner);
}
