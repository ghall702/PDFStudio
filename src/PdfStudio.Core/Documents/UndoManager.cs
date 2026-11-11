using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public interface IUndoableEdit
{
    string Name { get; }
    /// <summary>Called with the PDFium gate held.</summary>
    void Undo(PdfDocument doc);
    /// <summary>Called with the PDFium gate held.</summary>
    void Redo(PdfDocument doc);
}

/// <summary>
/// Undo/redo for a document. Structural page edits record their inverse directly; content edits (text, images,
/// annotations, redaction…) store whole-page snapshots in a private in-memory "snapshot store" PDF, so any edit
/// PDFium can make is undoable without each feature having to write its own inverse.
/// </summary>
public sealed unsafe class UndoManager
{
    private readonly PdfDocument _doc;
    private readonly List<IUndoableEdit> _undo = new();
    private readonly List<IUndoableEdit> _redo = new();
    private IntPtr _store;
    private int _storeCount;
    private int _savedDepth;
    private bool _savedStateUnreachable;
    public int MaxDepth { get; set; } = 200;

    public event EventHandler? StateChanged;

    internal UndoManager(PdfDocument doc) => _doc = doc;

    public bool CanUndo { get { lock (_undo) return _undo.Count > 0; } }
    public bool CanRedo { get { lock (_undo) return _redo.Count > 0; } }
    public string? UndoName { get { lock (_undo) return _undo.Count > 0 ? _undo[^1].Name : null; } }
    public string? RedoName { get { lock (_undo) return _redo.Count > 0 ? _redo[^1].Name : null; } }
    public bool IsDirty { get { lock (_undo) return _savedStateUnreachable || _undo.Count != _savedDepth; } }

    internal void MarkSaved()
    {
        lock (_undo) { _savedDepth = _undo.Count; _savedStateUnreachable = false; }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets all history (e.g. for a freshly generated document).</summary>
    public void ClearHistory()
    {
        lock (_undo) { _undo.Clear(); _redo.Clear(); _savedDepth = 0; _savedStateUnreachable = false; }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Records an edit that has already been applied.</summary>
    public void Push(IUndoableEdit edit)
    {
        lock (_undo)
        {
            if (_savedDepth > _undo.Count) _savedStateUnreachable = true; // saved state was in the redo branch
            _redo.Clear();
            _undo.Add(edit);
            if (_undo.Count > MaxDepth)
            {
                _undo.RemoveAt(0);
                if (_savedDepth == 0) _savedStateUnreachable = true; else _savedDepth--;
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool UndoLast()
    {
        IUndoableEdit e;
        lock (_undo) { if (_undo.Count == 0) return false; e = _undo[^1]; _undo.RemoveAt(_undo.Count - 1); }
        using (PdfiumGate.Enter()) e.Undo(_doc);
        lock (_undo) _redo.Add(e);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool RedoLast()
    {
        IUndoableEdit e;
        lock (_undo) { if (_redo.Count == 0) return false; e = _redo[^1]; _redo.RemoveAt(_redo.Count - 1); }
        using (PdfiumGate.Enter()) e.Redo(_doc);
        lock (_undo) _undo.Add(e);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // ---- snapshot store (gate must be held) ----

    internal IntPtr Store => _store == IntPtr.Zero ? (_store = FPDF_CreateNewDocument()) : _store;

    /// <summary>Copies page <paramref name="index"/> of the document into the store; returns its store index.</summary>
    internal int Snapshot(int index)
    {
        _doc.CloseAllPages();
        int idx = index;
        if (FPDF_ImportPagesByIndex(Store, _doc.Handle, &idx, new CULong(1), _storeCount) == 0)
            throw new InvalidOperationException("Could not snapshot page for undo.");
        return _storeCount++;
    }

    /// <summary>Copies store page <paramref name="storeIndex"/> into the document at <paramref name="index"/>.</summary>
    internal void ImportFromStore(int storeIndex, int index)
    {
        _doc.CloseAllPages();
        int s = storeIndex;
        if (FPDF_ImportPagesByIndex(_doc.Handle, Store, &s, new CULong(1), index) == 0)
            throw new InvalidOperationException("Could not restore page from undo history.");
    }

    internal void DisposeStore()
    {
        if (_store != IntPtr.Zero) { FPDF_CloseDocument(_store); _store = IntPtr.Zero; }
    }
}

/// <summary>Swaps a page with a stored snapshot (content edits). Symmetric: undo and redo do the same thing.</summary>
internal sealed class PageSnapshotEdit : IUndoableEdit
{
    private readonly long _pageKey;
    private int _storeIndex;
    public string Name { get; }

    public PageSnapshotEdit(string name, long pageKey, int storeIndex) { Name = name; _pageKey = pageKey; _storeIndex = storeIndex; }

    private void Swap(PdfDocument doc)
    {
        int index = doc.IndexOf(_pageKey);
        if (index < 0) return;
        int current = doc.Undo.Snapshot(index);
        doc.RemovePageRaw(index);
        doc.Undo.ImportFromStore(_storeIndex, index);
        _storeIndex = current;
        doc.MarkContentChanged(index);
    }

    public void Undo(PdfDocument doc) => Swap(doc);
    public void Redo(PdfDocument doc) => Swap(doc);
}

/// <summary>Several edits applied as one step.</summary>
public sealed class CompositeEdit : IUndoableEdit
{
    private readonly List<IUndoableEdit> _edits;
    public string Name { get; }
    public CompositeEdit(string name, IEnumerable<IUndoableEdit> edits) { Name = name; _edits = edits.ToList(); }
    public void Undo(PdfDocument doc) { for (int i = _edits.Count - 1; i >= 0; i--) _edits[i].Undo(doc); }
    public void Redo(PdfDocument doc) { foreach (var e in _edits) e.Redo(doc); }
}

/// <summary>An edit expressed as two delegates (both run with the gate held).</summary>
public sealed class DelegateEdit : IUndoableEdit
{
    private readonly Action<PdfDocument> _undo, _redo;
    public string Name { get; }
    public DelegateEdit(string name, Action<PdfDocument> undo, Action<PdfDocument> redo) { Name = name; _undo = undo; _redo = redo; }
    public void Undo(PdfDocument doc) => _undo(doc);
    public void Redo(PdfDocument doc) => _redo(doc);
}
