namespace PdfStudio.Core.Rendering;

/// <summary>
/// Thread-safe LRU keyed by <see cref="RenderKey"/>, bounded by bytes (not item count). Holds whatever the platform
/// uses for a finished bitmap (a frozen WPF BitmapSource); the native PDFium buffer is released as soon as that
/// exists, so each cached page exists in memory exactly once.
/// </summary>
public sealed class BitmapCache<T> where T : class
{
    private readonly object _lock = new();
    private readonly Dictionary<RenderKey, LinkedListNode<Entry>> _map = new();
    private readonly LinkedList<Entry> _lru = new();
    private long _bytes;

    private sealed record Entry(RenderKey Key, T Value, long Cost);

    public BitmapCache(Func<long> budget) => Budget = budget;

    /// <summary>Current byte budget (re-read on every insert, so it adapts to memory pressure).</summary>
    public Func<long> Budget { get; set; }
    public long Bytes { get { lock (_lock) return _bytes; } }
    public int Count { get { lock (_lock) return _map.Count; } }
    public long Hits, Misses, Evictions;
    /// <summary>Called (inside the lock) for evicted/removed values — e.g. to free native buffers.</summary>
    public Action<T>? OnRemoved { get; set; }

    public bool TryGet(RenderKey key, out T value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node); _lru.AddFirst(node);
                value = node.Value.Value; Hits++;
                return true;
            }
        }
        Misses++;
        value = null!;
        return false;
    }

    public bool Contains(RenderKey key) { lock (_lock) return _map.ContainsKey(key); }

    public void Add(RenderKey key, T value, long cost)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var old)) { _lru.Remove(old); _bytes -= old.Value.Cost; _map.Remove(key); OnRemoved?.Invoke(old.Value.Value); }
            var node = _lru.AddFirst(new Entry(key, value, cost));
            _map[key] = node;
            _bytes += cost;
            TrimLocked(Budget(), key);
        }
    }

    /// <summary>Best cached bitmap for a page at any size/version (used as a scaled stand-in while the exact one renders).</summary>
    public bool TryGetAny(long docId, long pageKey, Func<RenderKey, double> score, out RenderKey bestKey, out T value)
    {
        lock (_lock)
        {
            double best = double.MaxValue;
            LinkedListNode<Entry>? found = null;
            foreach (var n in _map.Values)
            {
                var k = n.Value.Key;
                if (k.DocId != docId || k.PageKey != pageKey || !k.IsWholePage) continue;
                var s = score(k);
                if (s < best) { best = s; found = n; }
            }
            if (found != null) { bestKey = found.Value.Key; value = found.Value.Value; return true; }
        }
        bestKey = default; value = null!;
        return false;
    }

    public void Trim(long targetBytes) { lock (_lock) TrimLocked(targetBytes, null); }

    private void TrimLocked(long target, RenderKey? keep)
    {
        while (_bytes > target && _lru.Last != null)
        {
            var last = _lru.Last;
            if (keep.HasValue && last.Value.Key.Equals(keep.Value) && _lru.Count == 1) break;
            _lru.RemoveLast();
            _map.Remove(last.Value.Key);
            _bytes -= last.Value.Cost;
            Evictions++;
            OnRemoved?.Invoke(last.Value.Value);
        }
    }

    public void RemoveDocument(long docId)
    {
        lock (_lock)
            foreach (var k in _map.Keys.Where(k => k.DocId == docId).ToList()) { var n = _map[k]; _lru.Remove(n); _bytes -= n.Value.Cost; _map.Remove(k); OnRemoved?.Invoke(n.Value.Value); }
    }

    public void RemovePage(long docId, long pageKey, int keepVersion)
    {
        lock (_lock)
            foreach (var k in _map.Keys.Where(k => k.DocId == docId && k.PageKey == pageKey && k.Version != keepVersion).ToList())
            { var n = _map[k]; _lru.Remove(n); _bytes -= n.Value.Cost; _map.Remove(k); OnRemoved?.Invoke(n.Value.Value); }
    }

    public void Clear() { lock (_lock) { if (OnRemoved != null) foreach (var e in _lru) OnRemoved(e.Value); _map.Clear(); _lru.Clear(); _bytes = 0; } }
}

/// <summary>
/// Adaptive memory budgets. Caches get a share of physical RAM (4% for page bitmaps, ≤ 640 MB at default settings, 1.5% for thumbnails, clamped)
/// and are halved while the system reports high memory load, so the app uses spare RAM for speed but gives it back
/// when Windows needs it.
/// </summary>
public static class MemoryBudget
{
    private static long _total;
    private static volatile bool _pressure;
    private static Timer? _timer;

    public static long TotalPhysicalBytes
    {
        get
        {
            if (_total == 0) _total = Math.Max(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, 2L << 30);
            return _total;
        }
    }

    public static bool UnderPressure => _pressure;
    public static event Action<bool>? PressureChanged;

    /// <summary>User-adjustable multiplier from Settings ▸ Performance (0.5 = conservative, 2 = generous).</summary>
    public static double UserScale { get; set; } = 1.0;

    public static long PageCacheBytes
    {
        get
        {
            long b = (long)(TotalPhysicalBytes * 0.04 * UserScale);
            b = Math.Clamp(b, 160L << 20, (long)((640L << 20) * Math.Max(1, UserScale)));
            return _pressure ? b / 3 : b;
        }
    }

    public static long ThumbnailCacheBytes
    {
        get
        {
            long b = (long)(TotalPhysicalBytes * 0.015 * UserScale);
            b = Math.Clamp(b, 48L << 20, 384L << 20);
            return _pressure ? b / 3 : b;
        }
    }

    /// <summary>How much file data an unedited document may keep inside PDFium before it is recycled (≈1.5% RAM, 96–256 MB).</summary>
    public static long PdfiumRetainedBytes => _pressure ? 48L << 20 : Math.Clamp((long)(TotalPhysicalBytes * 0.015), 96L << 20, 256L << 20);

    /// <summary>Starts sampling system memory load every 2 s (cheap; no allocation).</summary>
    public static void StartMonitoring()
    {
        _timer ??= new Timer(_ => Sample(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static void Sample()
    {
        var info = GC.GetGCMemoryInfo();
        bool high = info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes * 0.95;
        if (high != _pressure) { _pressure = high; PressureChanged?.Invoke(high); }
    }

    /// <summary>For tests / diagnostics.</summary>
    public static void SimulatePressure(bool on) { _pressure = on; PressureChanged?.Invoke(on); }
}
