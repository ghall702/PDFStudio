using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Rendering;
using PdfStudio.Services;

namespace PdfStudio.Controls;

/// <summary>Pages being dragged between grids/tabs/windows (in-process).</summary>
public sealed record PageDragPayload(PdfDocument Source, int[] Pages);

/// <summary>
/// Large-thumbnail page grid (and, with one narrow column, the sidebar strip). Virtualised: only visible cells have
/// visuals; scrolling moves one transform. Supports multi-select, drag-reorder with an insertion bar, dropping files
/// between pages, dragging pages to other documents or out to Explorer/Finder.
/// </summary>
public sealed class PageGrid : FrameworkElement
{
    public const string PagesFormat = "PDFStudio.Pages";
    private readonly VisualCollection _children;
    private readonly ContainerVisual _content = new();
    private readonly TranslateTransform _translate = new();
    private readonly DrawingVisual _overlay = new();
    private readonly Dictionary<int, DrawingVisual> _cells = new();
    private PdfDocument? _doc;
    private IReadOnlyList<PageInfo> _pages = Array.Empty<PageInfo>();
    private double _offY, _targetY;
    private bool _animating, _hooked;
    private TimeSpan _last;
    private int _cols = 1;
    private double _cellW, _cellH, _gapX, _gapY, _marginX;
    private int _insertIndex = -1;
    private Point _downPoint;
    private int _downIndex = -1;
    private bool _maybeDrag;
    private int _hover = -1;

    public RenderHub? Hub { get; set; }
    public HashSet<int> Selection { get; } = new();
    public int Anchor { get; private set; } = -1;
    public bool Compact { get; set; }
    /// <summary>Thumbnail width in DIP (Ctrl+wheel changes it in the grid).</summary>
    public double ThumbWidth { get; set; } = 200;
    public int CurrentPage { get => _current; set { _current = value; RedrawAll(); } }
    private int _current = -1;

    public event EventHandler? SelectionChanged;
    public event EventHandler<int>? PageActivated;
    public event Action<string[], int>? FilesDropped;
    public event Action<PageDragPayload, int, bool>? PagesDropped; // payload, insert index, copy
    public event Action<int[], int>? MoveRequested;
    public Func<int[], string?>? ExportForDrag { get; set; }
    public Action<Point>? ContextMenuRequested { get; set; }

    public PageGrid()
    {
        _children = new VisualCollection(this) { _content };
        _content.Transform = _translate;
        _content.Children.Add(_overlay);
        AllowDrop = true;
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        SizeChanged += (_, _) => Relayout();
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];
    public Brush Background { get; set; } = Brushes.Transparent;
    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));

    public PdfDocument? Document
    {
        get => _doc;
        set
        {
            if (_doc != null) { _doc.Changed -= OnChanged; Hub?.CancelAll(this); }
            _doc = value;
            if (_doc != null) _doc.Changed += OnChanged;
            Selection.Clear(); Anchor = -1; _offY = _targetY = 0;
            Relayout();
        }
    }

    private void OnChanged(object? s, DocumentChangedEventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
    {
        if (e.Kind != PageChangeKind.Content) Selection.RemoveWhere(i => _doc == null || i >= _doc.PageCount);
        Relayout();
    });

    // ------------------------------------------------------------------ layout

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

    public void Relayout()
    {
        if (_doc == null || _doc.IsDisposed) { _pages = Array.Empty<PageInfo>(); Clear(); return; }
        _pages = _doc.Pages;
        double w = Math.Max(80, ActualWidth);
        if (Compact)
        {
            _marginX = 14; _gapX = 0; _gapY = 14; _cols = 1;
            _cellW = w - 2 * _marginX; _cellH = _cellW * 1.32 + 22;
        }
        else
        {
            _gapX = 34; _gapY = 26; _cellW = ThumbWidth; _cellH = ThumbWidth * 1.36 + 34;
            _cols = Math.Max(1, (int)((w - 40 + _gapX) / (_cellW + _gapX)));
            _marginX = (w - (_cols * _cellW + (_cols - 1) * _gapX)) / 2;
        }
        _offY = Math.Clamp(_offY, 0, MaxOffset);
        _targetY = Math.Clamp(_targetY, 0, MaxOffset);
        _translate.Y = -Math.Round(_offY * Dpi) / Dpi;
        Clear();
        UpdateCells();
    }

    private void Clear() { foreach (var v in _cells.Values) _content.Children.Remove(v); _cells.Clear(); }

    private double ExtentHeight => _pages.Count == 0 ? 0 : Math.Ceiling(_pages.Count / (double)_cols) * (_cellH + _gapY) + 24;
    private double MaxOffset => Math.Max(0, ExtentHeight - ActualHeight);

    private Rect CellRect(int i) => new(_marginX + (i % _cols) * (_cellW + _gapX), 18 + (i / _cols) * (_cellH + _gapY), _cellW, _cellH);

    /// <summary>The page image rect inside a cell (aspect-fit into the thumbnail box).</summary>
    private Rect PageRect(int i)
    {
        var c = CellRect(i);
        double boxH = c.Height - (Compact ? 22 : 34);
        var p = _pages[i];
        double s = Math.Min(c.Width / p.Width, boxH / p.Height);
        double w = p.Width * s, h = p.Height * s;
        double x = Math.Round((c.X + (c.Width - w) / 2) * Dpi) / Dpi, y = Math.Round((c.Y + (boxH - h) / 2) * Dpi) / Dpi;
        return new Rect(x, y, Math.Round(w * Dpi) / Dpi, Math.Round(h * Dpi) / Dpi);
    }

    private (int first, int last) VisibleRange(double margin)
    {
        if (_pages.Count == 0) return (0, -1);
        int r0 = Math.Max(0, (int)((_offY - margin - 18) / (_cellH + _gapY)));
        int r1 = (int)((_offY + ActualHeight + margin) / (_cellH + _gapY)) + 1;
        return (Math.Min(_pages.Count - 1, r0 * _cols), Math.Min(_pages.Count - 1, (r1 + 1) * _cols - 1));
    }

    private void UpdateCells()
    {
        if (_doc == null || Hub == null) return;
        var (f, l) = VisibleRange(ActualHeight);
        foreach (var k in _cells.Keys.Where(k => k < f || k > l).ToList()) { _content.Children.Remove(_cells[k]); _cells.Remove(k); }
        for (int i = f; i <= l; i++)
            if (!_cells.ContainsKey(i)) { var v = new DrawingVisual(); _cells[i] = v; _content.Children.Insert(0, v); DrawCell(i, v); }
        RequestThumbs();
        DrawOverlay();
    }

    private RenderKey ThumbKey(int i)
    {
        var pr = PageRect(i);
        int px = (int)Math.Ceiling(pr.Width * Dpi / 32.0) * 32; // shared sizes: grid and sidebar reuse bitmaps
        return ViewportPlanner.ThumbnailKey(_doc!.Id, _pages[i], Math.Max(32, px));
    }

    private void RequestThumbs()
    {
        if (_doc == null || Hub == null) return;
        var (vf, vl) = VisibleRange(0);
        var (pf, pl) = VisibleRange(ActualHeight * 1.5);
        var wanted = new HashSet<RenderKey>();
        double centre = _offY + ActualHeight / 2;
        for (int i = pf; i <= pl; i++)
        {
            var k = ThumbKey(i);
            wanted.Add(k);
            bool vis = i >= vf && i <= vl;
            Hub.Request(_doc, k, vis ? RenderPriority.VisibleThumbnail : RenderPriority.PrefetchThumbnail, Math.Abs(CellRect(i).Y - centre), this, true, OnThumbsReady);
        }
        Hub.CancelStale(this, wanted);
    }

    private void OnThumbsReady() { foreach (var kv in _cells) DrawCell(kv.Key, kv.Value); }
    private void RedrawAll() { foreach (var kv in _cells) DrawCell(kv.Key, kv.Value); }

    private static readonly Brush Paper = Brushes.White;
    private static readonly Pen Edge = new(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), 1);
    private static readonly Brush Shadow = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));

    private void DrawCell(int i, DrawingVisual v)
    {
        if (_doc == null || Hub == null || i >= _pages.Count) return;
        var accent = (Brush)(TryFindResource("Accent") ?? Brushes.DodgerBlue);
        var text = (Brush)(TryFindResource("TextSecondary") ?? Brushes.Gray);
        var pr = PageRect(i);
        bool sel = Selection.Contains(i);
        using var dc = v.RenderOpen();
        if (sel) dc.DrawRoundedRectangle(null, new Pen(accent, 3), new Rect(pr.X - 5, pr.Y - 5, pr.Width + 10, pr.Height + 10), 6, 6);
        else if (i == _hover) dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(70, 10, 132, 255)), 3), new Rect(pr.X - 5, pr.Y - 5, pr.Width + 10, pr.Height + 10), 6, 6);
        dc.DrawRectangle(Shadow, null, new Rect(pr.X, pr.Y + 1.5, pr.Width, pr.Height + 1.5));
        dc.DrawRectangle(Paper, null, pr);
        var key = ThumbKey(i);
        if (Hub.Thumbnails.TryGet(key, out var bmp) || Hub.Thumbnails.TryGetAny(_doc.Id, _pages[i].Key, k => (k.Version == _pages[i].Version ? 0 : 1e6) + Math.Abs(k.FullWidth - key.FullWidth), out _, out bmp)
            || Hub.Pages.TryGetAny(_doc.Id, _pages[i].Key, k => k.Version == _pages[i].Version ? k.FullWidth : 1e6 + k.FullWidth, out _, out bmp))
            dc.DrawImage(bmp, pr);
        dc.DrawRectangle(null, Edge, pr);
        // Page number: plain, or a filled pill when selected / current (as in the reference screenshots).
        var label = _doc.GetPageLabelCached(i) ?? (i + 1).ToString(CultureInfo.CurrentCulture);
        var ft = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), Compact ? 11.5 : 13, sel ? Brushes.White : text, Dpi);
        var c = CellRect(i);
        double ly = c.Bottom - (Compact ? 18 : 26);
        var pill = new Rect(c.X + (c.Width - ft.Width) / 2 - 8, ly - 3, ft.Width + 16, ft.Height + 6);
        if (sel) dc.DrawRoundedRectangle(accent, null, pill, 6, 6);
        else if (i == _current && Compact) dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(40, 10, 132, 255)), null, pill, 6, 6);
        dc.DrawText(ft, new Point(pill.X + 8, ly));
    }

    private void DrawOverlay()
    {
        using var dc = _overlay.RenderOpen();
        if (_insertIndex < 0 || _pages.Count == 0) return;
        var accent = (Brush)(TryFindResource("Accent") ?? Brushes.DodgerBlue);
        Rect r;
        if (_insertIndex < _pages.Count) { var c = CellRect(_insertIndex); r = Compact ? new Rect(c.X, c.Y - _gapY / 2 - 2, c.Width, 4) : new Rect(c.X - _gapX / 2 - 2, c.Y, 4, c.Height - 30); }
        else { var c = CellRect(_pages.Count - 1); r = Compact ? new Rect(c.X, c.Bottom + _gapY / 2 - 2, c.Width, 4) : new Rect(c.Right + _gapX / 2 - 2, c.Y, 4, c.Height - 30); }
        dc.DrawRoundedRectangle(accent, null, r, 2, 2);
    }

    // ------------------------------------------------------------------ scrolling

    private void ScrollTo(double y, bool animate)
    {
        _targetY = Math.Clamp(y, 0, MaxOffset);
        if (!animate) { _offY = _targetY; Apply(); return; }
        if (!_hooked) { _hooked = true; _last = TimeSpan.Zero; CompositionTarget.Rendering += Frame; }
        _animating = true;
    }

    private void Frame(object? s, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _last) return;
        double dt = _last == TimeSpan.Zero ? 16.7 : (t - _last).TotalMilliseconds; _last = t;
        double k = 1 - Math.Exp(-dt / 36);
        _offY += (_targetY - _offY) * k;
        if (Math.Abs(_targetY - _offY) < 0.4) { _offY = _targetY; _animating = false; }
        Apply();
        if (!_animating) { CompositionTarget.Rendering -= Frame; _hooked = false; }
    }

    private void Apply()
    {
        _translate.Y = -Math.Round(_offY * Dpi) / Dpi;
        UpdateCells();
    }

    public void EnsureVisible(int i)
    {
        if (i < 0 || i >= _pages.Count) return;
        var c = CellRect(i);
        if (c.Top < _offY + 8) ScrollTo(c.Top - 16, true);
        else if (c.Bottom > _offY + ActualHeight - 8) ScrollTo(c.Bottom - ActualHeight + 16, true);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Compact)
        {
            ThumbWidth = Math.Clamp(ThumbWidth * Math.Exp(e.Delta / 1200.0), 110, 420);
            Relayout(); e.Handled = true; return;
        }
        bool notch = e.Delta % 120 == 0;
        ScrollTo((notch && _animating ? _targetY : _offY) - e.Delta / 120.0 * 70, notch);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ selection & input

    public int IndexAt(Point p)
    {
        double y = p.Y + _offY;
        for (int i = VisibleRange(0).first; i <= VisibleRange(0).last && i < _pages.Count; i++)
        {
            var c = CellRect(i);
            if (c.Contains(new Point(p.X, y))) return i;
        }
        return -1;
    }

    /// <summary>Insertion position (0..count) for a point: the gap nearest to it.</summary>
    private int InsertionAt(Point p)
    {
        if (_pages.Count == 0) return 0;
        double y = p.Y + _offY;
        int row = Math.Clamp((int)((y - 18 + _gapY / 2) / (_cellH + _gapY)), 0, (_pages.Count - 1) / _cols);
        if (Compact) { int idx = (int)Math.Round((y - 18) / (_cellH + _gapY)); return Math.Clamp(idx, 0, _pages.Count); }
        int col = (int)Math.Round((p.X - _marginX) / (_cellW + _gapX));
        return Math.Clamp(row * _cols + Math.Clamp(col, 0, _cols), 0, _pages.Count);
    }

    private void SetSelection(IEnumerable<int> items, int anchor)
    {
        Selection.Clear(); foreach (var i in items) Selection.Add(i);
        Anchor = anchor;
        RedrawAll();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll() => SetSelection(Enumerable.Range(0, _pages.Count), 0);
    public void Select(int i) { SetSelection(new[] { i }, i); EnsureVisible(i); }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        int i = IndexAt(p);
        if (e.ChangedButton == MouseButton.Right)
        {
            if (i >= 0 && !Selection.Contains(i)) SetSelection(new[] { i }, i);
            ContextMenuRequested?.Invoke(p);
            e.Handled = true; return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        if (i < 0) { if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) SetSelection(Array.Empty<int>(), -1); return; }
        if (e.ClickCount == 2) { PageActivated?.Invoke(this, i); return; }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && Anchor >= 0)
            SetSelection(Enumerable.Range(Math.Min(Anchor, i), Math.Abs(i - Anchor) + 1), Anchor);
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var s = Selection.ToHashSet();
            if (!s.Add(i)) s.Remove(i);
            SetSelection(s, i);
        }
        else if (!Selection.Contains(i)) SetSelection(new[] { i }, i);
        _downPoint = p; _downIndex = i; _maybeDrag = true;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        int h = e.LeftButton == MouseButtonState.Released ? IndexAt(p) : _hover;
        if (h != _hover) { int old = _hover; _hover = h; if (old >= 0 && _cells.TryGetValue(old, out var ov)) DrawCell(old, ov); if (h >= 0 && _cells.TryGetValue(h, out var nv)) DrawCell(h, nv); }
        if (!_maybeDrag || e.LeftButton != MouseButtonState.Pressed || _doc == null) return;
        if ((p - _downPoint).Length < SystemParameters.MinimumHorizontalDragDistance * 2) return;
        _maybeDrag = false;
        var pages = Selection.OrderBy(x => x).ToArray();
        if (pages.Length == 0) return;
        var data = new DataObject();
        data.SetData(PagesFormat, new PageDragPayload(_doc, pages));
        // For Explorer/Finder: a real PDF file of the dragged pages (copied on drop).
        try
        {
            var file = ExportForDrag?.Invoke(pages);
            if (file != null) data.SetData(DataFormats.FileDrop, new[] { file });
        }
        catch { }
        DragDrop.DoDragDrop(this, data, DragDropEffects.Copy | DragDropEffects.Move);
        _insertIndex = -1; DrawOverlay();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (_maybeDrag && _downIndex >= 0 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            SetSelection(new[] { _downIndex }, _downIndex);
        _maybeDrag = false;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hover >= 0) { int old = _hover; _hover = -1; if (_cells.TryGetValue(old, out var v)) DrawCell(old, v); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int n = _pages.Count;
        if (n == 0) return;
        int cur = Anchor < 0 ? 0 : Anchor;
        int next = e.Key switch
        {
            Key.Right => cur + 1, Key.Left => cur - 1, Key.Down => cur + _cols, Key.Up => cur - _cols, Key.Home => 0, Key.End => n - 1, _ => -999,
        };
        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { SelectAll(); e.Handled = true; return; }
        if (e.Key == Key.Enter && Anchor >= 0) { PageActivated?.Invoke(this, Anchor); e.Handled = true; return; }
        if (next == -999) return;
        next = Math.Clamp(next, 0, n - 1);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { var a = Selection.Count > 0 ? Selection.Min() : next; SetSelection(Enumerable.Range(Math.Min(a, next), Math.Abs(next - a) + 1), next); Anchor = next; }
        else Select(next);
        EnsureVisible(next);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ drop

    protected override void OnDragOver(DragEventArgs e)
    {
        var p = e.GetPosition(this);
        bool ours = e.Data.GetDataPresent(PagesFormat);
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        if (!ours && !files) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        if (ours && e.Data.GetData(PagesFormat) is PageDragPayload pl && pl.Source == _doc)
            e.Effects = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? DragDropEffects.Copy : DragDropEffects.Move;
        else e.Effects = DragDropEffects.Copy;
        _insertIndex = InsertionAt(p);
        DrawOverlay();
        // Edge auto-scroll.
        if (p.Y < 40) ScrollTo(_offY - 18, false); else if (p.Y > ActualHeight - 40) ScrollTo(_offY + 18, false);
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e) { _insertIndex = -1; DrawOverlay(); }

    protected override void OnDrop(DragEventArgs e)
    {
        int at = _insertIndex >= 0 ? _insertIndex : InsertionAt(e.GetPosition(this));
        _insertIndex = -1; DrawOverlay();
        if (e.Data.GetData(PagesFormat) is PageDragPayload pl)
        {
            if (pl.Source == _doc && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) MoveRequested?.Invoke(pl.Pages, at);
            else PagesDropped?.Invoke(pl, at, true);
            e.Effects = pl.Source == _doc ? DragDropEffects.Move : DragDropEffects.Copy;
        }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { FilesDropped?.Invoke(files, at); e.Effects = DragDropEffects.Copy; }
        e.Handled = true;
    }
}
