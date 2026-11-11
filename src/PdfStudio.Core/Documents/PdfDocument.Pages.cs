using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

/// <summary>Page organisation: move, insert, import, delete, rotate, duplicate, reverse, extract, crop, resize.</summary>
public sealed unsafe partial class PdfDocument
{
    /// <summary>Registers a page appended by a builder (no undo).</summary>
    internal void AppendRegistryPage(float w, float h)
    {
        lock (_pages) _pages.Add(new PageInfo(w, h));
        _forcedDirty = true;
        RaiseChanged(PageChangeKind.Structure);
    }

    /// <summary>Re-reads the page list from PDFium (after operations that bypass the registry).</summary>
    internal void ReloadRegistry() { RebuildPageRegistry(); RaiseChanged(PageChangeKind.Reset); }

    // ---- raw helpers (gate held; registry NOT updated) ----

    internal void RemovePageRaw(int index)
    {
        CloseAllPages();
        FPDFPage_Delete(_doc, index);
    }

    private FsSizeF RawSize(int index)
    {
        FsSizeF s;
        FPDF_GetPageSizeByIndexF(_doc, index, &s);
        return s;
    }

    private void MoveRaw(int[] indices, int dest)
    {
        CloseAllPages();
        fixed (int* p = indices)
            if (FPDF_MovePages(_doc, p, new CULong((nuint)indices.Length), dest) == 0)
                throw new InvalidOperationException("The pages could not be moved.");
    }

    /// <summary>Reorders PDFium pages and the registry to match <paramref name="order"/> (page keys).</summary>
    private void ApplyOrder(IReadOnlyList<long> order)
    {
        for (int target = 0; target < order.Count; target++)
        {
            int cur;
            lock (_pages) { cur = -1; for (int i = target; i < _pages.Count; i++) if (_pages[i].Key == order[target]) { cur = i; break; } }
            if (cur < 0 || cur == target) continue;
            MoveRaw(new[] { cur }, target);
            lock (_pages) { var p = _pages[cur]; _pages.RemoveAt(cur); _pages.Insert(target, p); }
        }
    }

    private long[] CurrentOrder() { lock (_pages) return _pages.Select(p => p.Key).ToArray(); }

    // ---- public page operations (each is one undo step) ----

    /// <summary>
    /// Moves the pages at <paramref name="indices"/> so they appear, in their current relative order, before the page
    /// that is currently at <paramref name="insertBefore"/> (PageCount = to the end). Returns the new indices.
    /// </summary>
    public int[] MovePages(IReadOnlyCollection<int> indices, int insertBefore)
    {
        using var g = PdfiumGate.Enter();
        var sorted = indices.Distinct().OrderBy(i => i).ToArray();
        if (sorted.Length == 0) return Array.Empty<int>();
        var before = CurrentOrder();
        int dest = insertBefore - sorted.Count(i => i < insertBefore);
        var moved = sorted.Select(i => before[i]).ToList();
        var rest = before.Where((k, i) => Array.BinarySearch(sorted, i) < 0).ToList();
        dest = Math.Clamp(dest, 0, rest.Count);
        var after = rest.Take(dest).Concat(moved).Concat(rest.Skip(dest)).ToArray();
        if (after.SequenceEqual(before)) return sorted;

        MoveRaw(sorted, dest);
        lock (_pages)
        {
            var map = _pages.ToDictionary(p => p.Key);
            _pages.Clear();
            _pages.AddRange(after.Select(k => map[k]));
        }
        Undo.Push(new DelegateEdit(sorted.Length == 1 ? "Move Page" : "Move Pages",
            d => { d.ApplyOrder(before); d.RaiseChanged(PageChangeKind.Structure); },
            d => { d.ApplyOrder(after); d.RaiseChanged(PageChangeKind.Structure); }));
        RaiseChanged(PageChangeKind.Structure);
        return Enumerable.Range(dest, sorted.Length).ToArray();
    }

    public void DeletePages(IReadOnlyCollection<int> indices)
    {
        using var g = PdfiumGate.Enter();
        var sorted = indices.Distinct().OrderBy(i => i).ToArray();
        if (sorted.Length == 0) return;
        if (sorted.Length >= PageCount) throw new InvalidOperationException("A PDF must keep at least one page.");
        var removed = new List<(int index, PageInfo info, int store)>();
        foreach (var i in sorted) removed.Add((i, GetPage(i), Undo.Snapshot(i)));
        DeleteRaw(sorted);

        Undo.Push(new DelegateEdit(sorted.Length == 1 ? "Delete Page" : "Delete Pages",
            d =>
            {
                foreach (var (index, info, store) in removed)
                {
                    d.Undo.ImportFromStore(store, index);
                    lock (d._pages) d._pages.Insert(index, info);
                    info.Version++;
                }
                d.RaiseChanged(PageChangeKind.Structure);
            },
            d =>
            {
                for (int k = 0; k < removed.Count; k++) removed[k] = (removed[k].index, removed[k].info, d.Undo.Snapshot(removed[k].index));
                d.DeleteRaw(sorted);
            }));
    }

    private void DeleteRaw(int[] sortedAscending)
    {
        CloseAllPages();
        for (int k = sortedAscending.Length - 1; k >= 0; k--)
        {
            FPDFPage_Delete(_doc, sortedAscending[k]);
            lock (_pages) _pages.RemoveAt(sortedAscending[k]);
        }
        RaiseChanged(PageChangeKind.Structure);
    }

    /// <summary>Inserts pages from another open document (copied) at <paramref name="index"/>.</summary>
    public int InsertPagesFrom(PdfDocument source, IReadOnlyList<int>? sourcePages, int index, string undoName = "Insert Pages")
    {
        using var g = PdfiumGate.Enter();
        if (ReferenceEquals(source, this)) return DuplicateInternal(sourcePages ?? Enumerable.Range(0, PageCount).ToArray(), index, undoName);
        var pages = (sourcePages ?? Enumerable.Range(0, source.PageCount).ToArray()).ToArray();
        if (pages.Length == 0) return 0;
        index = Math.Clamp(index, 0, PageCount);
        source.CloseAllPages();
        CloseAllPages();
        fixed (int* p = pages)
            if (FPDF_ImportPagesByIndex(_doc, source._doc, p, new CULong((nuint)pages.Length), index) == 0)
                throw new InvalidOperationException("The pages could not be inserted.");
        var infos = new List<PageInfo>();
        for (int k = 0; k < pages.Length; k++)
        {
            var s = RawSize(index + k);
            infos.Add(new PageInfo(s.Width, s.Height));
        }
        lock (_pages) _pages.InsertRange(index, infos);
        PushInsertUndo(undoName, infos);
        RaiseChanged(PageChangeKind.Structure);
        return pages.Length;
    }

    /// <summary>Inserts every page of a PDF file at <paramref name="index"/> (the file is opened, copied, closed).</summary>
    public int InsertFile(string path, int index, string? password = null)
    {
        using var src = Open(path, password);
        return InsertPagesFrom(src, null, index, "Insert " + Path.GetFileName(path));
    }

    private void PushInsertUndo(string name, List<PageInfo> infos)
    {
        int[] stores = Array.Empty<int>();
        int[] insertedAt = Array.Empty<int>();
        Undo.Push(new DelegateEdit(name,
            d =>
            {
                var idx = infos.Select(i => d.IndexOf(i.Key)).Where(i => i >= 0).OrderBy(i => i).ToArray();
                stores = idx.Select(i => d.Undo.Snapshot(i)).ToArray();
                d.DeleteRaw(idx);
                insertedAt = idx;
            },
            d =>
            {
                for (int k = 0; k < stores.Length; k++)
                {
                    d.Undo.ImportFromStore(stores[k], insertedAt[k]);
                    lock (d._pages) d._pages.Insert(insertedAt[k], infos[k]);
                }
                d.RaiseChanged(PageChangeKind.Structure);
            }));
    }

    private int DuplicateInternal(IReadOnlyList<int> pages, int index, string undoName)
    {
        var stores = pages.Select(i => Undo.Snapshot(i)).ToArray();
        index = Math.Clamp(index, 0, PageCount);
        var infos = new List<PageInfo>();
        for (int k = 0; k < stores.Length; k++)
        {
            Undo.ImportFromStore(stores[k], index + k);
            var s = RawSize(index + k);
            infos.Add(new PageInfo(s.Width, s.Height));
        }
        lock (_pages) _pages.InsertRange(index, infos);
        PushInsertUndo(undoName, infos);
        RaiseChanged(PageChangeKind.Structure);
        return stores.Length;
    }

    public int DuplicatePages(IReadOnlyCollection<int> indices)
    {
        using var g = PdfiumGate.Enter();
        var sorted = indices.Distinct().OrderBy(i => i).ToArray();
        return sorted.Length == 0 ? 0 : DuplicateInternal(sorted, sorted[^1] + 1, sorted.Length == 1 ? "Duplicate Page" : "Duplicate Pages");
    }

    public void InsertBlankPage(int index, float widthPt, float heightPt)
    {
        using var g = PdfiumGate.Enter();
        CloseAllPages();
        index = Math.Clamp(index, 0, PageCount);
        var page = FPDFPage_New(_doc, index, widthPt, heightPt);
        FPDFPage_GenerateContent(page);
        FPDF_ClosePage(page);
        var info = new PageInfo(widthPt, heightPt);
        lock (_pages) _pages.Insert(index, info);
        PushInsertUndo("Insert Blank Page", new List<PageInfo> { info });
        RaiseChanged(PageChangeKind.Structure);
    }

    public void RotatePages(IReadOnlyCollection<int> indices, int quarterTurnsClockwise)
    {
        using var g = PdfiumGate.Enter();
        var keys = indices.Distinct().Select(i => GetPage(i).Key).ToArray();
        RotateRaw(keys, quarterTurnsClockwise);
        Undo.Push(new DelegateEdit(keys.Length == 1 ? "Rotate Page" : "Rotate Pages",
            d => d.RotateRaw(keys, -quarterTurnsClockwise), d => d.RotateRaw(keys, quarterTurnsClockwise)));
    }

    private void RotateRaw(long[] keys, int quarterTurns)
    {
        foreach (var key in keys)
        {
            int i = IndexOf(key);
            if (i < 0) continue;
            var page = LoadPage(i);
            int r = ((FPDFPage_GetRotation(page) + quarterTurns) % 4 + 4) % 4;
            FPDFPage_SetRotation(page, r);
            // Rotation lives in the page dictionary; close so the next load sees the new geometry.
            CloseAllPages();
            MarkContentChanged(i);
        }
    }

    public void ReversePages(IReadOnlyCollection<int>? indices = null)
    {
        using var g = PdfiumGate.Enter();
        var before = CurrentOrder();
        var sel = (indices ?? Enumerable.Range(0, before.Length).ToArray()).Distinct().OrderBy(i => i).ToArray();
        var after = (long[])before.Clone();
        for (int k = 0; k < sel.Length; k++) after[sel[k]] = before[sel[sel.Length - 1 - k]];
        ApplyOrder(after);
        RaiseChanged(PageChangeKind.Structure);
        Undo.Push(new DelegateEdit("Reverse Pages",
            d => { d.ApplyOrder(before); d.RaiseChanged(PageChangeKind.Structure); },
            d => { d.ApplyOrder(after); d.RaiseChanged(PageChangeKind.Structure); }));
    }

    /// <summary>A new in-memory document containing copies of the given pages.</summary>
    public PdfDocument ExtractToNewDocument(IReadOnlyList<int> indices, string name = "Extracted pages")
    {
        var nd = CreateNew(name);
        using var g = PdfiumGate.Enter();
        CloseAllPages();
        var arr = indices.ToArray();
        fixed (int* p = arr)
            if (FPDF_ImportPagesByIndex(nd._doc, _doc, p, new CULong((nuint)arr.Length), 0) == 0)
                throw new InvalidOperationException("The pages could not be extracted.");
        FPDF_CopyViewerPreferences(nd._doc, _doc);
        nd.RebuildPageRegistry();
        return nd;
    }

    public void ExtractPages(IReadOnlyList<int> indices, string outputPath)
    {
        using var nd = ExtractToNewDocument(indices);
        nd.Save(outputPath, new SaveOptions { BecomeDocumentPath = false });
    }

    /// <summary>Generic content edit with snapshot undo. <paramref name="edit"/> returns false to abort (no undo entry).</summary>
    public bool EditPage(int index, string undoName, Func<IntPtr, bool> edit)
    {
        using var g = PdfiumGate.Enter();
        var key = GetPage(index).Key;
        int snap = Undo.Snapshot(index);
        var page = LoadPage(index);
        bool changed;
        try { changed = edit(page); }
        catch
        {
            // Roll back whatever partially happened.
            RemovePageRaw(index);
            Undo.ImportFromStore(snap, index);
            MarkContentChanged(index);
            throw;
        }
        if (!changed) return false;
        FPDFPage_GenerateContent(page);
        InvalidatePageHandles(index);
        MarkContentChanged(index);
        Undo.Push(new PageSnapshotEdit(undoName, key, snap));
        return true;
    }

    /// <summary>Sets the crop box (in unrotated page space, PDF units).</summary>
    public void CropPages(IReadOnlyCollection<int> indices, Func<int, (float l, float b, float r, float t)> box)
    {
        var edits = new List<IUndoableEdit>();
        foreach (var i in indices)
        {
            var b = box(i);
            EditPage(i, "Crop Page", page => { FPDFPage_SetCropBox(page, b.l, b.b, b.r, b.t); return true; });
        }
    }

    /// <summary>Gets the media box of a page (unrotated, PDF units).</summary>
    public (float l, float b, float r, float t) GetMediaBox(int index) => WithPage(index, page =>
    {
        float l, b, r, t;
        if (FPDFPage_GetMediaBox(page, &l, &b, &r, &t) == 0) { l = 0; b = 0; r = FPDF_GetPageWidthF(page); t = FPDF_GetPageHeightF(page); }
        return (l, b, r, t);
    });

    /// <summary>Changes paper size; content is scaled to fit (keeping proportions) and centred.</summary>
    public void ResizePages(IReadOnlyCollection<int> indices, float newWidthPt, float newHeightPt, bool scaleContent = true)
    {
        foreach (var i in indices)
        {
            EditPage(i, "Resize Page", page =>
            {
                float l, b, r, t;
                if (FPDFPage_GetMediaBox(page, &l, &b, &r, &t) == 0) { l = 0; b = 0; r = FPDF_GetPageWidthF(page); t = FPDF_GetPageHeightF(page); }
                float w = r - l, h = t - b;
                int rot = FPDFPage_GetRotation(page);
                float nw = rot % 2 == 1 ? newHeightPt : newWidthPt, nh = rot % 2 == 1 ? newWidthPt : newHeightPt;
                if (scaleContent)
                {
                    float s = Math.Min(nw / w, nh / h);
                    var m = new FsMatrix(s, 0, 0, s, (nw - w * s) / 2 - l * s, (nh - h * s) / 2 - b * s);
                    var clip = new FsRectF(l, t, r, b);
                    FPDFPage_TransFormWithClip(page, &m, &clip);
                }
                FPDFPage_SetMediaBox(page, 0, 0, nw, nh);
                FPDFPage_SetCropBox(page, 0, 0, nw, nh);
                return true;
            });
        }
    }

    /// <summary>Flattens annotations and form fields into page content (irreversible except by undo).</summary>
    public void FlattenPages(IReadOnlyCollection<int> indices, bool forPrint = false)
    {
        foreach (var i in indices)
            EditPage(i, "Flatten", page => FPDFPage_Flatten(page, forPrint ? 1 : 0) == 1);
    }
}
