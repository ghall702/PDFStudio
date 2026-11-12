using System.Runtime.InteropServices;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed class PdfPasswordRequiredException : Exception
{
    public bool WrongPassword { get; }
    public PdfPasswordRequiredException(bool wrong) : base(wrong ? "The password is incorrect." : "This PDF is protected by a password.") => WrongPassword = wrong;
}

public sealed class PdfOpenException : Exception
{
    public int PdfiumError { get; }
    public PdfOpenException(string message, int code) : base(message) => PdfiumError = code;
}

/// <summary>A page as the app sees it: a stable key (survives reordering) plus a version bumped on every edit.</summary>
public sealed class PageInfo
{
    private static long _nextKey;
    public long Key { get; } = Interlocked.Increment(ref _nextKey);
    /// <summary>Incremented whenever the page's appearance changes (render caches compare it).</summary>
    public int Version { get; internal set; }
    /// <summary>Displayed size in points (rotation applied).</summary>
    public float Width { get; internal set; }
    public float Height { get; internal set; }
    /// <summary>True until the real size has been read (progressive opening of huge files); the size is then a guess.</summary>
    public bool IsProvisional { get; internal set; }
    internal PageInfo(float w, float h) { Width = w; Height = h; }
    internal PageInfo(long key, float w, float h) { Key = key; Width = w; Height = h; }
}

public enum PageChangeKind { Content, Structure, Reset, Sizes }

public sealed class DocumentChangedEventArgs : EventArgs
{
    public PageChangeKind Kind { get; init; }
    public IReadOnlyList<long> PageKeys { get; init; } = Array.Empty<long>();
}

/// <summary>
/// An open PDF. Wraps a PDFium document with: a stable page registry, an LRU of loaded page handles, form-fill
/// environment, undo/redo, change notifications and atomic saving. All PDFium access goes through
/// <see cref="PdfiumGate"/>; public methods acquire it themselves and are safe to call from any thread.
/// </summary>
public sealed unsafe partial class PdfDocument : IDisposable
{
    private IntPtr _doc;
    private PdfByteSource? _source;
    private readonly List<PageInfo> _pages = new();
    private readonly LinkedList<(long key, IntPtr page, IntPtr textPage)> _openPages = new();
    private const int MaxOpenPages = 6;
    private IntPtr _form;
    private IntPtr _formInfo;
    private bool _disposed;

    private static long _nextId;
    /// <summary>Process-unique id (render cache keys).</summary>
    public long Id { get; } = Interlocked.Increment(ref _nextId);
    public string? FilePath { get; private set; }
    public string DisplayName { get; set; } = "Untitled document";
    public bool IsDirty => Undo.IsDirty || _forcedDirty;
    private bool _forcedDirty;
    public UndoManager Undo { get; }
    public bool HasForms => _form != IntPtr.Zero && FormType != 0;
    public int FormType { get; private set; }
    public int SignatureCount { get; private set; }
    public bool IsEncrypted { get; private set; }
    public string? Password { get; private set; }
    public long FileSize { get; private set; }

    public event EventHandler<DocumentChangedEventArgs>? Changed;

    internal IntPtr Handle => _doc;

    private PdfDocument() => Undo = new UndoManager(this);

    // ------------------------------------------------------------------ opening

    /// <param name="progressivePageSizes">
    /// Viewer opening: read the first pages' sizes now and the rest in the background (each page size is a random read
    /// at its object's position, which on slow or cold storage costs a seek per page). Layout uses the last known size
    /// until the real one arrives; <see cref="GetPage"/> always returns the exact size.
    /// </param>
    public static PdfDocument Open(string path, string? password = null, bool progressivePageSizes = false)
    {
        var src = new FileByteSource(path);
        try
        {
            var d = OpenSource(src, password, progressivePageSizes);
            d.FilePath = Path.GetFullPath(path);
            d.DisplayName = Path.GetFileNameWithoutExtension(path);
            d.FileSize = src.Length;
            return d;
        }
        catch { src.Dispose(); throw; }
    }

    /// <summary>Opens from any byte source (benchmarks use a slowed-down source to model hard disks and network shares).</summary>
    public static PdfDocument OpenSourceForBenchmark(PdfByteSource source, string name, bool progressivePageSizes)
    {
        var d = OpenSource(source, null, progressivePageSizes);
        d.DisplayName = name;
        d.FileSize = source.Length;
        return d;
    }

    public static PdfDocument OpenBytes(byte[] data, string? password = null, string name = "Untitled document")
    {
        var src = new MemoryByteSource(data);
        try
        {
            var d = OpenSource(src, password);
            d.DisplayName = name;
            d.FileSize = data.Length;
            return d;
        }
        catch { src.Dispose(); throw; }
    }

    public static PdfDocument CreateNew(string name = "Untitled document")
    {
        using var g = PdfiumGate.Enter();
        var d = new PdfDocument { _doc = FPDF_CreateNewDocument(), DisplayName = name };
        d._forcedDirty = true;
        return d;
    }

    private bool _progressive;
    internal static int ProgressiveMinExact = 16;
    internal static int ProgressiveBudgetMs = 25;

    private static PdfDocument OpenSource(PdfByteSource src, string? password, bool progressive = false)
    {
        using var g = PdfiumGate.Enter();
        var pw = PdfStrings.Utf8Z(password);
        IntPtr doc;
        fixed (byte* p = pw) doc = FPDF_LoadCustomDocument(src.Access, password is null ? null : p);
        if (doc == IntPtr.Zero)
        {
            int err = PdfiumLibrary.LastError;
            if (err == ErrPassword) throw new PdfPasswordRequiredException(password is not null);
            throw new PdfOpenException(PdfiumLibrary.DescribeLastError(), err);
        }
        var d = new PdfDocument { _doc = doc, _source = src, Password = password, _progressive = progressive };
        d.IsEncrypted = FPDF_GetSecurityHandlerRevision(doc) >= 0;
        d.SignatureCount = FPDF_GetSignatureCount(doc);
        d.RebuildPageRegistry();
        d.InitForms();
        return d;
    }

    private void InitForms()
    {
        FormType = FPDF_GetFormType(_doc);
        if (FormType == 0) return;
        // Version-1 FPDF_FORMFILLINFO with every callback null: PDFium null-checks them all.
        _formInfo = (IntPtr)NativeMemory.AllocZeroed(512);
        *(int*)_formInfo = 1;
        _form = FPDFDOC_InitFormFillEnvironment(_doc, (void*)_formInfo);
        if (_form != IntPtr.Zero)
        {
            FPDF_SetFormFieldHighlightColor(_form, 0, new CULong(0xFFE4EEFF));
            FPDF_SetFormFieldHighlightAlpha(_form, 90);
        }
    }

    internal IntPtr FormHandle => _form;

    private void RebuildPageRegistry()
    {
        CloseAllPages();
        int n = FPDF_GetPageCount(_doc);
        lock (_pages)
        {
            _pages.Clear();
            _pages.Capacity = Math.Max(_pages.Capacity, n);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        FsSizeF last = new() { Width = 612, Height = 792 };
        int exact = 0;
        for (int i = 0; i < n; i++)
        {
            // Progressive: the first pages (what's on screen first) exactly, then stop after ~25 ms.
            if (_progressive && i >= ProgressiveMinExact && sw.ElapsedMilliseconds >= ProgressiveBudgetMs) break;
            FsSizeF s;
            FPDF_GetPageSizeByIndexF(_doc, i, &s);
            lock (_pages) _pages.Add(new PageInfo(s.Width, s.Height));
            last = s; exact++;
        }
        if (exact == n) return;
        lock (_pages)
            for (int i = exact; i < n; i++) _pages.Add(new PageInfo(last.Width, last.Height) { IsProvisional = true });
        PageSizesComplete = false;
        _ = Task.Run(FillProvisionalSizes);
    }

    /// <summary>Background: reads the remaining page sizes in small batches (below on-screen work), then re-lays out if any differed.</summary>
    private void FillProvisionalSizes()
    {
        List<(PageInfo info, int index)> todo;
        lock (_pages) todo = _pages.Select((p, i) => (p, i)).Where(x => x.p.IsProvisional).ToList();
        bool changed = false;
        int since = 0;
        for (int k = 0; k < todo.Count && !_disposed; k += 24)
        {
            using (var g = PdfiumGate.Enter(GatePriority.Prefetch))
            {
                if (_disposed) return;
                foreach (var (info, hint) in todo.Skip(k).Take(24))
                {
                    if (!info.IsProvisional) continue;
                    int idx;
                    lock (_pages) idx = hint < _pages.Count && _pages[hint] == info ? hint : -1;
                    if (idx < 0) idx = IndexOf(info.Key); // pages were reordered meanwhile
                    if (idx < 0) continue;
                    FsSizeF s;
                    FPDF_GetPageSizeByIndexF(_doc, idx, &s);
                    if (Math.Abs(s.Width - info.Width) > 0.01f || Math.Abs(s.Height - info.Height) > 0.01f) { info.Width = s.Width; info.Height = s.Height; changed = true; since++; }
                    info.IsProvisional = false;
                }
            }
            if (since > 0 && k % 480 == 456) { RaiseChanged(PageChangeKind.Sizes); since = 0; }
        }
        if (changed && !_disposed) RaiseChanged(PageChangeKind.Sizes);
        PageSizesComplete = true;
    }

    /// <summary>False while page sizes are still being read in the background (progressive opening).</summary>
    public bool PageSizesComplete { get; private set; } = true;

    private void EnsureExactSize(PageInfo info)
    {
        using var g = PdfiumGate.Enter(GatePriority.Interactive);
        if (!info.IsProvisional || _disposed) return;
        int idx = IndexOf(info.Key);
        if (idx < 0) return;
        FsSizeF s;
        FPDF_GetPageSizeByIndexF(_doc, idx, &s);
        info.Width = s.Width; info.Height = s.Height;
        info.IsProvisional = false;
    }

    // ------------------------------------------------------------------ page registry

    public int PageCount { get { lock (_pages) return _pages.Count; } }

    public IReadOnlyList<PageInfo> Pages { get { lock (_pages) return _pages.ToArray(); } }

    public PageInfo GetPage(int index)
    {
        PageInfo info;
        lock (_pages) info = _pages[index];
        if (info.IsProvisional) EnsureExactSize(info);
        return info;
    }

    public int IndexOf(long pageKey)
    {
        lock (_pages)
            for (int i = 0; i < _pages.Count; i++) if (_pages[i].Key == pageKey) return i;
        return -1;
    }

    internal void RaiseChanged(PageChangeKind kind, params long[] keys)
        => Changed?.Invoke(this, new DocumentChangedEventArgs { Kind = kind, PageKeys = keys });

    internal void MarkContentChanged(int index)
    {
        PageInfo p;
        lock (_pages) p = _pages[index];
        p.Version++;
        FsSizeF s;
        FPDF_GetPageSizeByIndexF(_doc, index, &s);
        p.Width = s.Width; p.Height = s.Height;
        RaiseChanged(PageChangeKind.Content, p.Key);
    }

    // ------------------------------------------------------------------ page handles (call inside the gate)

    /// <summary>Returns a loaded FPDF_PAGE for index (cached). Caller must hold the gate.</summary>
    internal IntPtr LoadPage(int index)
    {
        long key;
        lock (_pages) key = _pages[index].Key;
        for (var n = _openPages.First; n != null; n = n.Next)
        {
            if (n.Value.key == key)
            {
                if (n != _openPages.First) { _openPages.Remove(n); _openPages.AddFirst(n); }
                return n.Value.page;
            }
        }
        var page = FPDF_LoadPage(_doc, index);
        Interlocked.Increment(ref _pagesLoadedSinceRecycle);
        if (page == IntPtr.Zero) throw new InvalidOperationException($"Page {index + 1} could not be loaded: {PdfiumLibrary.DescribeLastError()}");
        if (_form != IntPtr.Zero) FORM_OnAfterLoadPage(page, _form);
        _openPages.AddFirst((key, page, IntPtr.Zero));
        while (_openPages.Count > MaxOpenPages)
        {
            var last = _openPages.Last!.Value;
            _openPages.RemoveLast();
            ClosePageHandles(last.page, last.textPage);
        }
        return page;
    }

    /// <summary>Loaded FPDF_TEXTPAGE for index (cached alongside the page). Caller must hold the gate.</summary>
    internal IntPtr LoadTextPage(int index)
    {
        var page = LoadPage(index);
        var node = _openPages.First!; // LoadPage moved it to the front
        if (node.Value.textPage != IntPtr.Zero) return node.Value.textPage;
        var tp = FPDFText_LoadPage(page);
        node.Value = (node.Value.key, page, tp);
        return tp;
    }

    /// <summary>Drops cached handles for one page (after content edits, text pages are stale).</summary>
    internal void InvalidatePageHandles(int index)
    {
        long key;
        lock (_pages) key = _pages[index].Key;
        for (var n = _openPages.First; n != null; n = n.Next)
        {
            if (n.Value.key != key) continue;
            if (n.Value.textPage != IntPtr.Zero) { FPDFText_ClosePage(n.Value.textPage); n.Value = (key, n.Value.page, IntPtr.Zero); }
            return;
        }
    }

    private long _pagesLoadedSinceRecycle;
    public int RecycleCount { get; private set; }

    /// <summary>
    /// Rough size of file data PDFium has pulled into memory (it keeps stream data once read): pages loaded since
    /// the last recycle × average bytes per page.
    /// </summary>
    public long EstimatedRetainedBytes => PageCount == 0 ? 0 : Interlocked.Read(ref _pagesLoadedSinceRecycle) * (FileSize / Math.Max(1, PageCount));

    /// <summary>True when the PDFium handle can be reopened without losing anything (no in-memory edits).</summary>
    public bool CanRecycle => _source is FileByteSource && !Undo.CanUndo && !Undo.CanRedo && !IsDirty && !_disposed;

    /// <summary>
    /// Returns PDFium's retained file data to the OS by closing and reopening the document on the same file
    /// handle (≈ 15 ms even for 800 MB files). Page keys/versions are unchanged, so render caches stay valid.
    /// Does nothing if the document has unsaved edits or the estimate is below <paramref name="thresholdBytes"/>.
    /// </summary>
    public bool MaybeRecycle(long thresholdBytes, GatePriority priority = GatePriority.Background)
    {
        if (EstimatedRetainedBytes < thresholdBytes || !CanRecycle) return false;
        using var g = PdfiumGate.Enter(priority);
        if (!CanRecycle) return false;
        var pw = PdfStrings.Utf8Z(Password);
        IntPtr fresh;
        fixed (byte* p = pw) fresh = FPDF_LoadCustomDocument(_source!.Access, Password is null ? null : p);
        if (fresh == IntPtr.Zero) return false;
        CloseAllPages();
        CloseFonts();
        if (_form != IntPtr.Zero) { FPDFDOC_ExitFormFillEnvironment(_form); _form = IntPtr.Zero; }
        if (_formInfo != IntPtr.Zero) { NativeMemory.Free((void*)_formInfo); _formInfo = IntPtr.Zero; }
        FPDF_CloseDocument(_doc);
        _doc = fresh;
        InitForms();
        Interlocked.Exchange(ref _pagesLoadedSinceRecycle, 0);
        RecycleCount++;
        return true;
    }

    /// <summary>Releases parsed page data held by PDFium (call when idle or under memory pressure).</summary>
    public void ReleasePageCache()
    {
        using var g = PdfiumGate.Enter(GatePriority.Background);
        if (!_disposed) CloseAllPages();
    }

    internal void CloseAllPages()
    {
        foreach (var (_, page, tp) in _openPages) ClosePageHandles(page, tp);
        _openPages.Clear();
    }

    private void ClosePageHandles(IntPtr page, IntPtr textPage)
    {
        if (textPage != IntPtr.Zero) FPDFText_ClosePage(textPage);
        if (_form != IntPtr.Zero) FORM_OnBeforeClosePage(page, _form);
        FPDF_ClosePage(page);
    }

    /// <summary>Runs <paramref name="action"/> with the loaded page while holding the gate.</summary>
    public T WithPage<T>(int index, Func<IntPtr, T> action, GatePriority priority = GatePriority.Interactive)
    {
        using var g = PdfiumGate.Enter(priority);
        ThrowIfDisposed();
        return action(LoadPage(index));
    }

    public T WithTextPage<T>(int index, Func<IntPtr, IntPtr, T> action, GatePriority priority = GatePriority.Interactive)
    {
        using var g = PdfiumGate.Enter(priority);
        ThrowIfDisposed();
        var tp = LoadTextPage(index);
        return action(LoadPage(index), tp);
    }

    // ------------------------------------------------------------------ rendering

    /// <summary>
    /// Renders a region of a page. The page is laid out at fullWidth×fullHeight pixels; the returned buffer covers
    /// the rectangle (x, y, w, h) of that layout (a "tile"). Returns null when cancelled.
    /// </summary>
    public PixelBuffer? Render(int index, int fullWidth, int fullHeight, int x, int y, int w, int h,
        RenderOptions options, GatePriority priority, CancellationToken ct)
    {
        if (w <= 0 || h <= 0) return null;
        var buf = PixelBuffer.Allocate(w, h);
        try
        {
            using var g = PdfiumGate.Enter(priority, ct);
            ThrowIfDisposed();
            if (ct.IsCancellationRequested) { buf.Dispose(); return null; }
            var page = LoadPage(index);
            var bmp = FPDFBitmap_CreateEx(w, h, BitmapBgra, (void*)buf.Pointer, buf.Stride);
            try
            {
                FPDFBitmap_FillRect(bmp, 0, 0, w, h, new CULong(options.PaperColor));
                int flags = options.Flags;
                if (options.Progressive)
                {
                    using var pause = new RenderPause(ct);
                    int status = FPDF_RenderPageBitmap_Start(bmp, page, -x, -y, fullWidth, fullHeight, 0, flags, pause.Pointer);
                    while (status == RenderToBeContinued && !ct.IsCancellationRequested)
                        status = FPDF_RenderPage_Continue(page, pause.Pointer);
                    FPDF_RenderPage_Close(page);
                    if (ct.IsCancellationRequested) { buf.Dispose(); return null; }
                }
                else
                {
                    FPDF_RenderPageBitmap(bmp, page, -x, -y, fullWidth, fullHeight, 0, flags);
                }
                if (_form != IntPtr.Zero && options.DrawForms)
                    FPDF_FFLDraw(_form, bmp, page, -x, -y, fullWidth, fullHeight, 0, flags);
            }
            finally { FPDFBitmap_Destroy(bmp); }
            return buf;
        }
        catch (OperationCanceledException) { buf.Dispose(); return null; }
        catch { buf.Dispose(); throw; }
    }

    public PixelBuffer? RenderPage(int index, double scale, RenderOptions? options = null, GatePriority priority = GatePriority.Interactive, CancellationToken ct = default)
    {
        var p = GetPage(index);
        int w = Math.Max(1, (int)Math.Round(p.Width * scale)), h = Math.Max(1, (int)Math.Round(p.Height * scale));
        return Render(index, w, h, 0, 0, w, h, options ?? RenderOptions.Display, priority, ct);
    }

    // ------------------------------------------------------------------ metadata

    public string GetMetaText(string tag)
    {
        using var g = PdfiumGate.Enter();
        var t = PdfStrings.Utf8Z(tag);
        fixed (byte* pt = t)
        {
            var tp = pt;
            return PdfStrings.ReadUtf16((b, l) => FPDF_GetMetaText(_doc, tp, (void*)b, new CULong((nuint)l)).Value);
        }
    }

    public string? GetPageLabel(int index)
    {
        using var g = PdfiumGate.Enter();
        var s = PdfStrings.ReadUtf16((b, l) => FPDF_GetPageLabel(_doc, index, (void*)b, new CULong((nuint)l)).Value);
        return s.Length == 0 ? null : s;
    }

    public int FileVersion
    {
        get { using var g = PdfiumGate.Enter(); int v; return FPDF_GetFileVersion(_doc, &v) != 0 ? v : 17; }
    }

    // ------------------------------------------------------------------ saving

    /// <summary>
    /// Writes the document to <paramref name="path"/> atomically (temp file in the same folder, then replace).
    /// Never touches the destination if writing fails.
    /// </summary>
    public void Save(string path, SaveOptions? options = null, CancellationToken ct = default)
    {
        options ??= new SaveOptions();
        path = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(path)!;
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                SaveTo(fs, options, ct);
                fs.Flush(true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        if (options.BecomeDocumentPath)
        {
            FilePath = path;
            DisplayName = Path.GetFileNameWithoutExtension(path);
            FileSize = new FileInfo(path).Length;
            Undo.MarkSaved();
            _forcedDirty = false;
        }
    }

    public void SaveTo(Stream stream, SaveOptions? options = null, CancellationToken ct = default)
    {
        options ??= new SaveOptions();
        using var g = PdfiumGate.Enter(GatePriority.Background, ct);
        ThrowIfDisposed();
        CommitForms();
        using var sink = new PdfWriteSink(stream);
        uint flags = options.RemoveSecurity ? SaveRemoveSecurity : SaveNoIncremental;
        int ok = options.Version > 0
            ? FPDF_SaveWithVersion(_doc, sink.Writer, new CULong(flags), options.Version)
            : FPDF_SaveAsCopy(_doc, sink.Writer, new CULong(flags));
        if (ok == 0 || sink.Error != null) throw new IOException("The PDF could not be written.", sink.Error);
    }

    public byte[] SaveToBytes(SaveOptions? options = null)
    {
        using var ms = new MemoryStream();
        SaveTo(ms, options);
        return ms.ToArray();
    }

    private void CommitForms()
    {
        if (_form != IntPtr.Zero) FORM_ForceToKillFocus(_form);
    }

    public void MarkDirty() { _forcedDirty = true; }

    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(PdfDocument)); }

    public void Dispose()
    {
        if (_disposed) return;
        using (PdfiumGate.Enter())
        {
            _disposed = true;
            CloseAllPages();
            CloseFonts();
            Undo.DisposeStore();
            if (_form != IntPtr.Zero) { FPDFDOC_ExitFormFillEnvironment(_form); _form = IntPtr.Zero; }
            if (_formInfo != IntPtr.Zero) { NativeMemory.Free((void*)_formInfo); _formInfo = IntPtr.Zero; }
            if (_doc != IntPtr.Zero) { FPDF_CloseDocument(_doc); _doc = IntPtr.Zero; }
        }
        _source?.Dispose();
        _source = null;
    }

    public bool IsDisposed => _disposed;
}

public sealed class SaveOptions
{
    /// <summary>Update FilePath/dirty state (Save / Save As). False for "Save a copy" and exports.</summary>
    public bool BecomeDocumentPath { get; init; } = true;
    public bool RemoveSecurity { get; init; }
    /// <summary>PDF version ×10 (e.g. 17), or 0 to keep.</summary>
    public int Version { get; init; }
}

public sealed class RenderOptions
{
    public int Flags { get; init; } = FlagAnnot | FlagLcdText | FlagRenderLimitedImageCache;
    public bool Progressive { get; init; } = true;
    public bool DrawForms { get; init; } = true;
    /// <summary>BGRA as 0xAARRGGBB.</summary>
    public uint PaperColor { get; init; } = 0xFFFFFFFF;

    public static readonly RenderOptions Display = new() { Flags = FlagAnnot | FlagLcdText | FlagRenderLimitedImageCache };
    public static readonly RenderOptions Thumbnail = new() { Flags = FlagAnnot | FlagRenderLimitedImageCache, Progressive = false };
    public static readonly RenderOptions Export = new() { Flags = FlagAnnot, Progressive = false };
    public static readonly RenderOptions Print = new() { Flags = FlagAnnot | FlagPrinting, Progressive = false };
    public static RenderOptions Grayscale(RenderOptions o) => new() { Flags = o.Flags | FlagGrayscale, Progressive = o.Progressive, DrawForms = o.DrawForms };
}

/// <summary>A 32-bit BGRA bitmap in native memory (no GC pressure, no LOH churn while scrolling).</summary>
public sealed unsafe class PixelBuffer : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public IntPtr Pointer { get; private set; }
    public long ByteCount => (long)Stride * Height;

    private PixelBuffer(int w, int h)
    {
        Width = w; Height = h; Stride = w * 4;
        Pointer = (IntPtr)NativeMemory.Alloc((nuint)((long)Stride * h));
        GC.AddMemoryPressure(ByteCount);
    }

    public static PixelBuffer Allocate(int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)w * h > 400_000_000) throw new ArgumentOutOfRangeException(nameof(w), "Bitmap size is out of range.");
        return new PixelBuffer(w, h);
    }

    public Span<byte> Span => new((void*)Pointer, checked((int)ByteCount));

    public void Dispose()
    {
        if (Pointer == IntPtr.Zero) return;
        NativeMemory.Free((void*)Pointer);
        Pointer = IntPtr.Zero;
        GC.RemoveMemoryPressure(ByteCount);
        GC.SuppressFinalize(this);
    }

    ~PixelBuffer() { if (Pointer != IntPtr.Zero) { NativeMemory.Free((void*)Pointer); GC.RemoveMemoryPressure(ByteCount); } }
}
