using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;

namespace PdfStudio.Controls;

/// <summary>What tools need from the document view hosting them.</summary>
public interface IEditorHost
{
    PdfDocument Document { get; }
    (byte R, byte G, byte B) MarkupColor { get; }
    float StrokeWidth { get; }
    void OpenUri(string uri);
    void GoTo(int page, float? yPoints);
    void BeginTextEdit(int page, TextBlock block);
    void SelectImage(int page, PageImage image);
    void ClearSelection();
    void SetStatus(string text);
    void OnSelectionChanged(string? selectedText);
    /// <summary>Asks for a note/text (returns null if cancelled).</summary>
    string? Prompt(string title, string label, string initial = "");
    byte[]? PendingStamp { get; }
    void StampPlaced();
}

/// <summary>Shared helpers: page geometry and display↔PDF conversions.</summary>
public abstract class ToolBase : IViewTool
{
    protected readonly IEditorHost Host;
    protected ToolBase(IEditorHost host) => Host = host;
    public virtual Cursor Cursor => Cursors.Arrow;
    protected PdfDocument Doc => Host.Document;
    protected PageGeometry Geo(int page) => Doc.GetGeometry(page);

    protected static readonly Brush SelBrush = Freeze(new SolidColorBrush(Color.FromArgb(70, 10, 132, 255)));
    protected static readonly Pen SelPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(10, 132, 255)), 1.5));
    protected static readonly Pen DashPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(10, 132, 255)), 1.2) { DashStyle = DashStyles.Dash });
    protected static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>PDF-space rect → content coordinates.</summary>
    protected Rect ToContent(PdfView v, int page, RectF r)
    {
        var (x, y, w, h) = Geo(page).ToDisplay(r);
        return v.ContentRect(page, new Rect(x, y, w, h));
    }

    protected (float x, float y) ToPdf(PagePoint p) => Geo(p.Page).ToPdf((float)p.X, (float)p.Y);

    public virtual bool OnPointerDown(PdfView view, PagePoint? at, Point viewPoint, MouseButtonEventArgs e) => false;
    public virtual void OnPointerMove(PdfView view, PagePoint? at, Point viewPoint, MouseEventArgs e) { }
    public virtual void OnPointerUp(PdfView view, PagePoint? at, Point viewPoint, MouseButtonEventArgs e) { }
    public virtual bool OnKey(PdfView view, KeyEventArgs e) => false;
    public virtual void DrawOverlay(PdfView view, DrawingContext dc) { }
    public virtual void Attach(PdfView view) { }
    public virtual void Detach(PdfView view) { }
}

/// <summary>Default tool: select and copy text, follow links. Double-click selects a word, triple-click a line.</summary>
public sealed class SelectTool : ToolBase
{
    public SelectTool(IEditorHost host) : base(host) { }
    public override Cursor Cursor => Cursors.IBeam;

    public int Page { get; private set; } = -1;
    private int _anchor = -1, _caret = -1;
    private List<RectF> _rects = new();
    private bool _dragging;
    private List<PageLink>? _links;
    private int _linksPage = -1;

    public bool HasSelection => Page >= 0 && _anchor >= 0 && _caret >= 0 && _anchor != _caret;
    public IReadOnlyList<RectF> SelectionRects => _rects;
    public string SelectedText => HasSelection ? Doc.GetText(Page, Math.Min(_anchor, _caret), Math.Abs(_caret - _anchor)) : "";

    public void Clear(PdfView v) { Page = -1; _anchor = _caret = -1; _rects.Clear(); v.InvalidateOverlay(); Host.OnSelectionChanged(null); }

    private PageLink? LinkAt(PagePoint p)
    {
        if (_linksPage != p.Page) { try { _links = Doc.GetLinks(p.Page); } catch { _links = new(); } _linksPage = p.Page; }
        var (x, y) = ToPdf(p);
        return _links?.FirstOrDefault(l => l.Rect.Contains(x, y, 1));
    }

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p || e.ChangedButton != MouseButton.Left) return false;
        if (LinkAt(p) is { } link && e.ClickCount == 1 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            if (link.Uri != null) Host.OpenUri(link.Uri); else if (link.TargetPage >= 0) Host.GoTo(link.TargetPage, link.TargetY);
            return true;
        }
        var (x, y) = ToPdf(p);
        int idx = Doc.CharIndexAt(p.Page, x, y, 6);
        if (e.ClickCount >= 2 && idx >= 0) { SelectUnit(view, p.Page, idx, e.ClickCount >= 3); return true; }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && Page == p.Page && idx >= 0) { _caret = idx; Update(view); return true; }
        Page = p.Page; _anchor = _caret = idx; _rects.Clear(); _dragging = true;
        view.InvalidateOverlay();
        return true;
    }

    private void SelectUnit(PdfView view, int page, int idx, bool line)
    {
        var chars = Doc.GetChars(page);
        bool Stop(char c) => line ? c is '\n' or '\r' : char.IsWhiteSpace(c) || char.IsPunctuation(c) && c != '\'' && c != '-';
        int s = idx, t = idx;
        while (s > 0 && !Stop(chars[s - 1].Ch)) s--;
        while (t < chars.Count - 1 && !Stop(chars[t + 1].Ch)) t++;
        Page = page; _anchor = s; _caret = t + 1;
        Update(view);
    }

    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e)
    {
        if (at is { } p && !_dragging) view.Cursor = LinkAt(p) != null ? Cursors.Hand : Cursors.IBeam;
        if (!_dragging || at is not { } q || q.Page != Page) return;
        var (x, y) = ToPdf(q);
        int idx = Doc.CharIndexAt(Page, x, y, 12);
        if (idx < 0) return;
        if (_anchor < 0) _anchor = idx;
        _caret = idx >= _anchor ? idx + 1 : idx;
        Update(view);
        // Auto-scroll near the edges while selecting.
        if (vp.Y < 30) view.ScrollBy(0, -20, false); else if (vp.Y > view.ActualHeight - 30) view.ScrollBy(0, 20, false);
    }

    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e) { _dragging = false; Host.OnSelectionChanged(HasSelection ? SelectedText : null); }

    private void Update(PdfView view)
    {
        _rects = HasSelection ? Doc.GetTextRects(Page, Math.Min(_anchor, _caret), Math.Abs(_caret - _anchor)).ToList() : new();
        view.InvalidateOverlay();
    }

    public override bool OnKey(PdfView view, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && HasSelection) { Clipboard.SetText(SelectedText); Host.SetStatus("Copied"); return true; }
        if (e.Key == Key.Escape && HasSelection) { Clear(view); return true; }
        return false;
    }

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        if (Page < 0) return;
        foreach (var r in _rects) dc.DrawRectangle(SelBrush, null, ToContent(view, Page, r));
    }
}

public sealed class HandTool : ToolBase
{
    public HandTool(IEditorHost host) : base(host) { }
    public override Cursor Cursor => Cursors.Hand;
    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e) { view.StartPan(vp); return false; }
}

public enum AnnotationTool { Highlight, Underline, StrikeOut, Ink, Note, Rectangle, Ellipse, Line, TextBox, Stamp, Link, Redline }

/// <summary>Markup and drawing. Text markup works on a drag-selection; shapes/text boxes on a dragged rectangle.</summary>
public sealed class AnnotateTool : ToolBase
{
    public AnnotationTool Kind { get; set; }
    public AnnotateTool(IEditorHost host, AnnotationTool kind) : base(host) => Kind = kind;
    public override Cursor Cursor => Kind is AnnotationTool.Highlight or AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Redline ? Cursors.IBeam : Kind == AnnotationTool.Ink ? Cursors.Pen : Cursors.Cross;

    private int _page = -1, _anchor = -1, _caret = -1;
    private PagePoint _start;
    private PagePoint _current;
    private readonly List<List<(float, float)>> _strokes = new();
    private bool _active;
    private List<RectF> _rects = new();

    private bool IsTextMarkup => Kind is AnnotationTool.Highlight or AnnotationTool.Underline or AnnotationTool.StrikeOut or AnnotationTool.Redline;

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p || e.ChangedButton != MouseButton.Left) return false;
        _page = p.Page; _start = _current = p; _active = true;
        if (IsTextMarkup)
        {
            var (x, y) = ToPdf(p);
            _anchor = _caret = Doc.CharIndexAt(p.Page, x, y, 6);
        }
        else if (Kind == AnnotationTool.Ink) { _strokes.Add(new() { ToPdf(p) }); }
        else if (Kind == AnnotationTool.Note) { _active = false; var (x, y) = ToPdf(p); var t = Host.Prompt("Add comment", "Comment"); if (!string.IsNullOrWhiteSpace(t)) AnnotationEditor.AddNote(Doc, p.Page, x, y - 20, t!); return true; }
        else if (Kind == AnnotationTool.Stamp && Host.PendingStamp is { } img)
        {
            _active = false;
            var (x, y) = ToPdf(p);
            using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKMemoryStream(img));
            float w = 160, h = codec != null ? w * codec.Info.Height / codec.Info.Width : 60;
            AnnotationEditor.AddImageStamp(Doc, p.Page, new RectF(x - w / 2, y - h / 2, x + w / 2, y + h / 2), img, "Signature");
            Host.StampPlaced();
            return true;
        }
        return true;
    }

    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e)
    {
        if (!_active || at is not { } p || p.Page != _page) return;
        _current = p;
        if (IsTextMarkup)
        {
            var (x, y) = ToPdf(p);
            int idx = Doc.CharIndexAt(_page, x, y, 12);
            if (idx >= 0) { if (_anchor < 0) _anchor = idx; _caret = idx >= _anchor ? idx + 1 : idx; _rects = Doc.GetTextRects(_page, Math.Min(_anchor, _caret), Math.Abs(_caret - _anchor)).ToList(); }
        }
        else if (Kind == AnnotationTool.Ink) _strokes[^1].Add(ToPdf(p));
        view.InvalidateOverlay();
    }

    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (!_active) return;
        _active = false;
        var c = Host.MarkupColor;
        try
        {
            switch (Kind)
            {
                case AnnotationTool.Highlight: if (_rects.Count > 0) AnnotationEditor.AddMarkup(Doc, _page, MarkupKind.Highlight, _rects, c); break;
                case AnnotationTool.Underline: if (_rects.Count > 0) AnnotationEditor.AddMarkup(Doc, _page, MarkupKind.Underline, _rects, c); break;
                case AnnotationTool.StrikeOut: if (_rects.Count > 0) AnnotationEditor.AddMarkup(Doc, _page, MarkupKind.StrikeOut, _rects, c); break;
                case AnnotationTool.Redline:
                    if (_rects.Count > 0) AnnotationEditor.AddRedline(Doc, _page, _rects, Host.Prompt("Redline", "Replacement text (leave empty to mark as deleted)"));
                    break;
                case AnnotationTool.Ink:
                    if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) // Shift keeps adding strokes to the same drawing
                    {
                        AnnotationEditor.AddInk(Doc, _page, _strokes.Select(s => (IReadOnlyList<(float x, float y)>)s.Select(p => (p.Item1, p.Item2)).ToList()).ToList(), c, Host.StrokeWidth);
                        _strokes.Clear();
                    }
                    break;
                default:
                    var r = DragRect();
                    if (r.Width < 4 || r.Height < 4) break;
                    switch (Kind)
                    {
                        case AnnotationTool.Rectangle: AnnotationEditor.AddShape(Doc, _page, ShapeAnnotKind.Square, r, c, Host.StrokeWidth); break;
                        case AnnotationTool.Ellipse: AnnotationEditor.AddShape(Doc, _page, ShapeAnnotKind.Circle, r, c, Host.StrokeWidth); break;
                        case AnnotationTool.Line:
                            var a = ToPdf(_start); var b = ToPdf(_current);
                            AnnotationEditor.AddShape(Doc, _page, ShapeAnnotKind.Line, new RectF(a.x, a.y, b.x, b.y), c, Host.StrokeWidth); break;
                        case AnnotationTool.TextBox:
                            var t = Host.Prompt("Text box", "Text");
                            if (!string.IsNullOrWhiteSpace(t)) AnnotationEditor.AddFreeText(Doc, _page, r, t!, 12, c);
                            break;
                        case AnnotationTool.Link:
                            var u = Host.Prompt("Add link", "Web address, or a page number in this document");
                            if (!string.IsNullOrWhiteSpace(u)) AnnotationEditor.AddLink(Doc, _page, r, int.TryParse(u, out var pg) ? $"#page={pg}" : u!.Contains("://") ? u : "https://" + u);
                            break;
                    }
                    break;
            }
        }
        catch (Exception ex) { Host.SetStatus("Couldn't add annotation: " + ex.Message); }
        _rects.Clear(); _anchor = _caret = -1;
        view.InvalidateOverlay();
    }

    private RectF DragRect()
    {
        var a = ToPdf(_start); var b = ToPdf(_current);
        return new RectF(Math.Min(a.x, b.x), Math.Min(a.y, b.y), Math.Max(a.x, b.x), Math.Max(a.y, b.y));
    }

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        if (_page < 0) return;
        var c = Host.MarkupColor;
        var brush = new SolidColorBrush(Color.FromArgb(110, c.R, c.G, c.B));
        foreach (var r in _rects) dc.DrawRectangle(brush, null, ToContent(view, _page, r));
        if (Kind == AnnotationTool.Ink)
        {
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)), Host.StrokeWidth * view.PointsToDip(_page)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            var g = Geo(_page);
            foreach (var s in _strokes)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                    for (int i = 0; i < s.Count; i++)
                    {
                        var (dx, dy) = g.ToDisplay(s[i].Item1, s[i].Item2);
                        var pt = view.ContentRect(_page, new Rect(dx, dy, 0, 0)).TopLeft;
                        if (i == 0) ctx.BeginFigure(pt, false, false); else ctx.LineTo(pt, true, true);
                    }
                dc.DrawGeometry(null, pen, geo);
            }
        }
        else if (_active && !IsTextMarkup)
        {
            var r = view.ContentRect(_page, new Rect(new Point(_start.X, _start.Y), new Point(_current.X, _current.Y)));
            if (Kind == AnnotationTool.Ellipse) dc.DrawEllipse(null, DashPen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
            else if (Kind == AnnotationTool.Line) dc.DrawLine(DashPen, view.ContentRect(_page, new Rect(_start.X, _start.Y, 0, 0)).TopLeft, view.ContentRect(_page, new Rect(_current.X, _current.Y, 0, 0)).TopLeft);
            else dc.DrawRectangle(null, DashPen, r);
        }
    }
}

/// <summary>Edit mode: click existing text to edit it in place, click an image to select it (move/resize with the mouse).</summary>
public sealed class EditTool : ToolBase
{
    public enum Target { TextAndImages, TextOnly, ImagesOnly }
    public Target Mode { get; set; }
    public EditTool(IEditorHost host, Target mode = Target.TextAndImages) : base(host) => Mode = mode;
    public override Cursor Cursor => Cursors.Arrow;

    private int _hoverPage = -1;
    private RectF? _hover;
    private int _selPage = -1;
    private PageImage? _selImage;
    private List<TextBlock>? _blocks;
    private List<PageImage>? _images;
    private int _cachePage = -1, _cacheVersion = -1;
    private enum Drag { None, Move, ResizeBR, ResizeTL, ResizeTR, ResizeBL }
    private Drag _drag;
    private PagePoint _dragStart;
    private RectF _origBounds;
    private RectF _live;

    private void Ensure(int page)
    {
        var v = Doc.GetPage(page).Version;
        if (_cachePage == page && _cacheVersion == v) return;
        _blocks = Mode == Target.ImagesOnly ? new() : TextEditor.GetBlocks(Doc, page);
        _images = Mode == Target.TextOnly ? new() : ImageEditor.GetImages(Doc, page);
        _cachePage = page; _cacheVersion = v;
    }

    public void Invalidate() { _cachePage = -1; }

    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e)
    {
        if (_drag != Drag.None && at is { } d && d.Page == _selPage)
        {
            var g = Geo(_selPage);
            var (x0, y0) = g.ToPdf((float)_dragStart.X, (float)_dragStart.Y);
            var (x1, y1) = g.ToPdf((float)d.X, (float)d.Y);
            float dx = x1 - x0, dy = y1 - y0;
            var b = _origBounds;
            _live = _drag switch
            {
                Drag.Move => new RectF(b.Left + dx, b.Bottom + dy, b.Right + dx, b.Top + dy),
                Drag.ResizeBR => KeepAspect(b, new RectF(b.Left, Math.Min(b.Top - 4, b.Bottom + dy), Math.Max(b.Left + 4, b.Right + dx), b.Top), anchorTopLeft: true),
                Drag.ResizeTL => KeepAspect(b, new RectF(Math.Min(b.Right - 4, b.Left + dx), b.Bottom, b.Right, Math.Max(b.Bottom + 4, b.Top + dy)), anchorTopLeft: false),
                Drag.ResizeTR => new RectF(b.Left, b.Bottom, Math.Max(b.Left + 4, b.Right + dx), Math.Max(b.Bottom + 4, b.Top + dy)),
                _ => new RectF(Math.Min(b.Right - 4, b.Left + dx), Math.Min(b.Top - 4, b.Bottom + dy), b.Right, b.Top),
            };
            view.InvalidateOverlay();
            return;
        }
        if (at is not { } p) { if (_hover != null) { _hover = null; view.InvalidateOverlay(); } return; }
        Ensure(p.Page);
        var (x, y) = ToPdf(p);
        RectF? h = null;
        if (_selImage != null && _selPage == p.Page)
        {
            var hd = HandleAt(view, p);
            view.Cursor = hd switch { Drag.Move => Cursors.SizeAll, Drag.ResizeBR or Drag.ResizeTL => Cursors.SizeNWSE, Drag.ResizeTR or Drag.ResizeBL => Cursors.SizeNESW, _ => Cursors.Arrow };
        }
        if (ImageEditor.HitTest(_images!, x, y) is { } img) { h = img.Bounds; if (_selImage == null) view.Cursor = Cursors.Hand; }
        else if (TextEditor.HitTest(_blocks!, x, y) is { } tb) { h = tb.Bounds; view.Cursor = Cursors.IBeam; }
        else if (_selImage == null) view.Cursor = Cursors.Arrow;
        if (!Equals(h, _hover) || _hoverPage != p.Page) { _hover = h; _hoverPage = p.Page; view.InvalidateOverlay(); }
    }

    private static RectF KeepAspect(RectF orig, RectF r, bool anchorTopLeft)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) // images keep proportions unless Shift is held
        {
            float aspect = orig.Width / Math.Max(1, orig.Height);
            float w = r.Width, h = w / aspect;
            return anchorTopLeft ? new RectF(r.Left, r.Top - h, r.Left + w, r.Top) : new RectF(r.Right - w, r.Bottom, r.Right, r.Bottom + h);
        }
        return r;
    }

    private Drag HandleAt(PdfView view, PagePoint p)
    {
        if (_selImage == null) return Drag.None;
        var r = ToContent(view, _selPage, _selImage.Bounds);
        var c = view.ContentRect(p.Page, new Rect(p.X, p.Y, 0, 0)).TopLeft;
        double t = 9;
        if ((c - r.BottomRight).Length < t) return Drag.ResizeBR;
        if ((c - r.TopLeft).Length < t) return Drag.ResizeTL;
        if ((c - r.TopRight).Length < t) return Drag.ResizeTR;
        if ((c - r.BottomLeft).Length < t) return Drag.ResizeBL;
        return r.Contains(c) ? Drag.Move : Drag.None;
    }

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p || e.ChangedButton != MouseButton.Left) return false;
        Ensure(p.Page);
        if (_selImage != null && _selPage == p.Page && HandleAt(view, p) is var hd && hd != Drag.None)
        {
            _drag = hd; _dragStart = p; _origBounds = _live = _selImage.Bounds;
            return true;
        }
        var (x, y) = ToPdf(p);
        if (ImageEditor.HitTest(_images!, x, y) is { } img)
        {
            _selImage = img; _selPage = p.Page;
            Host.SelectImage(p.Page, img);
            view.InvalidateOverlay();
            _drag = Drag.Move; _dragStart = p; _origBounds = _live = img.Bounds;
            return true;
        }
        _selImage = null;
        if (TextEditor.HitTest(_blocks!, x, y) is { } tb) { Host.BeginTextEdit(p.Page, tb); view.InvalidateOverlay(); return true; }
        Host.ClearSelection();
        view.InvalidateOverlay();
        return false;
    }

    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (_drag == Drag.None || _selImage == null) { _drag = Drag.None; return; }
        var d = _drag; _drag = Drag.None;
        var moved = Math.Abs(_live.Left - _origBounds.Left) + Math.Abs(_live.Top - _origBounds.Top) + Math.Abs(_live.Width - _origBounds.Width) + Math.Abs(_live.Height - _origBounds.Height);
        if (moved < 0.5) return;
        try
        {
            ImageEditor.SetBounds(Doc, _selPage, _selImage, _live);
            Invalidate(); Ensure(_selPage);
            _selImage = _images!.FirstOrDefault(i => Math.Abs(i.Bounds.Left - _live.Left) < 1 && Math.Abs(i.Bounds.Top - _live.Top) < 1) ?? _selImage;
            Host.SelectImage(_selPage, _selImage);
        }
        catch (Exception ex) { Host.SetStatus(ex.Message); }
        view.InvalidateOverlay();
    }

    public void SetSelectedImage(int page, PageImage? img) { _selPage = page; _selImage = img; Invalidate(); }

    public override bool OnKey(PdfView view, KeyEventArgs e)
    {
        if (_selImage != null && e.Key is Key.Delete or Key.Back)
        {
            ImageEditor.Delete(Doc, _selPage, _selImage); _selImage = null; Invalidate(); Host.ClearSelection(); view.InvalidateOverlay(); return true;
        }
        if (_selImage != null && e.Key == Key.Escape) { _selImage = null; Host.ClearSelection(); view.InvalidateOverlay(); return true; }
        return false;
    }

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        if (_hover is { } h && _hoverPage >= 0 && (_selImage == null || !Equals(h, _selImage.Bounds)))
            dc.DrawRectangle(null, DashPen, Inflate(ToContent(view, _hoverPage, h), 3));
        if (_selImage != null && _selPage >= 0)
        {
            var r = Inflate(ToContent(view, _selPage, _drag != Drag.None ? _live : _selImage.Bounds), 2);
            dc.DrawRectangle(null, DashPen, r);
            foreach (var pt in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight, new Point(r.Left + r.Width / 2, r.Top), new Point(r.Left + r.Width / 2, r.Bottom), new Point(r.Left, r.Top + r.Height / 2), new Point(r.Right, r.Top + r.Height / 2) })
                dc.DrawEllipse(Brushes.White, SelPen, pt, 5, 5);
        }
    }

    private static Rect Inflate(Rect r, double d) { r.Inflate(d, d); return r; }
}

/// <summary>Mark areas for redaction (applied with the Apply button).</summary>
public sealed class RedactTool : ToolBase
{
    public RedactTool(IEditorHost host) : base(host) { }
    public override Cursor Cursor => Cursors.Cross;
    public Dictionary<int, List<RectF>> Marks { get; } = new();
    private int _page = -1;
    private PagePoint _start, _cur;
    private bool _active;

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p) return false;
        // Double-click marks a word, like selecting text.
        if (e.ClickCount >= 2)
        {
            var (x, y) = ToPdf(p);
            int idx = Doc.CharIndexAt(p.Page, x, y, 4);
            if (idx >= 0)
            {
                var chars = Doc.GetChars(p.Page);
                int s = idx, t = idx;
                while (s > 0 && !char.IsWhiteSpace(chars[s - 1].Ch)) s--;
                while (t < chars.Count - 1 && !char.IsWhiteSpace(chars[t + 1].Ch)) t++;
                foreach (var r in Doc.GetTextRects(p.Page, s, t - s + 1)) Add(p.Page, r.Inflate(0.5f));
                view.InvalidateOverlay();
            }
            return true;
        }
        _page = p.Page; _start = _cur = p; _active = true;
        return true;
    }

    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e)
    {
        if (_active && at is { } p && p.Page == _page) { _cur = p; view.InvalidateOverlay(); }
    }

    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (!_active) return;
        _active = false;
        var r = Geo(_page).ToPdf((float)Math.Min(_start.X, _cur.X), (float)Math.Min(_start.Y, _cur.Y), (float)Math.Abs(_cur.X - _start.X), (float)Math.Abs(_cur.Y - _start.Y));
        if (r.Width > 2 && r.Height > 2) Add(_page, r);
        view.InvalidateOverlay();
        Host.SetStatus($"{Marks.Sum(m => m.Value.Count)} area(s) marked — choose Apply Redactions to remove the content permanently.");
    }

    private void Add(int page, RectF r) { if (!Marks.TryGetValue(page, out var l)) Marks[page] = l = new(); l.Add(r); }

    public override bool OnKey(PdfView view, KeyEventArgs e)
    {
        if (e.Key is Key.Back or Key.Delete && Marks.Count > 0) { var last = Marks.Keys.Last(); Marks[last].RemoveAt(Marks[last].Count - 1); if (Marks[last].Count == 0) Marks.Remove(last); view.InvalidateOverlay(); return true; }
        return false;
    }

    private static readonly Brush MarkFill = Freeze(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)));
    private static readonly Pen MarkPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(229, 56, 59)), 1.5));

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        foreach (var (page, list) in Marks) foreach (var r in list) dc.DrawRectangle(MarkFill, MarkPen, ToContent(view, page, r));
        if (_active) dc.DrawRectangle(MarkFill, MarkPen, view.ContentRect(_page, new Rect(new Point(_start.X, _start.Y), new Point(_cur.X, _cur.Y))));
    }
}

/// <summary>Distance measuring with a configurable scale (e.g. 1 cm = 1 m on a plan).</summary>
public sealed class MeasureTool : ToolBase
{
    public MeasureTool(IEditorHost host) : base(host) { }
    public override Cursor Cursor => Cursors.Cross;
    public double ScaleFactor { get; set; } = 1;   // real units per document unit
    public string Unit { get; set; } = "mm";
    private int _page = -1;
    private PagePoint _a, _b;
    private bool _active, _done;

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p) return false;
        _page = p.Page; _a = _b = p; _active = true; _done = false;
        return true;
    }
    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e) { if (_active && at is { } p && p.Page == _page) { _b = p; view.InvalidateOverlay(); Host.SetStatus(Label()); } }
    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e) { _active = false; _done = true; Host.SetStatus(Label()); view.InvalidateOverlay(); }

    private string Label()
    {
        double pts = Math.Sqrt(Math.Pow(_b.X - _a.X, 2) + Math.Pow(_b.Y - _a.Y, 2));
        double v = Unit switch { "in" => pts / 72, "cm" => pts / 72 * 2.54, "pt" => pts, _ => pts / 72 * 25.4 } * ScaleFactor;
        return $"{v:0.##} {Unit}";
    }

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        if (_page < 0 || !_active && !_done) return;
        var a = view.ContentRect(_page, new Rect(_a.X, _a.Y, 0, 0)).TopLeft; var b = view.ContentRect(_page, new Rect(_b.X, _b.Y, 0, 0)).TopLeft;
        var pen = new Pen(Brushes.OrangeRed, 1.5);
        dc.DrawLine(pen, a, b);
        dc.DrawEllipse(Brushes.OrangeRed, null, a, 3, 3); dc.DrawEllipse(Brushes.OrangeRed, null, b, 3, 3);
        var ft = new FormattedText(Label(), System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, Brushes.White, view.DpiScale);
        var mid = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2 - 22);
        dc.DrawRoundedRectangle(Brushes.OrangeRed, null, new Rect(mid.X - 4, mid.Y - 2, ft.Width + 8, ft.Height + 4), 4, 4);
        dc.DrawText(ft, mid);
    }
}

/// <summary>Draws rectangles for new form fields (Forms ▸ add field); the host turns them into pending fields.</summary>
public sealed class FieldTool : ToolBase
{
    public FieldTool(IEditorHost host) : base(host) { }
    public override Cursor Cursor => Cursors.Cross;
    public Core.Editing.NewFieldKind Kind { get; set; } = Core.Editing.NewFieldKind.Text;
    public List<Core.Editing.NewFormField> Pending { get; } = new();
    /// <summary>Called with a drawn rectangle; returns the configured field or null (cancelled).</summary>
    public Func<Core.Editing.NewFieldKind, int, RectF, Core.Editing.NewFormField?>? Configure { get; set; }
    public event Action? PendingChanged;
    private int _page = -1;
    private PagePoint _start, _cur;
    private bool _active;

    public override bool OnPointerDown(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (at is not { } p) return false;
        _page = p.Page; _start = _cur = p; _active = true;
        return true;
    }

    public override void OnPointerMove(PdfView view, PagePoint? at, Point vp, MouseEventArgs e)
    {
        if (_active && at is { } p && p.Page == _page) { _cur = p; view.InvalidateOverlay(); }
    }

    public override void OnPointerUp(PdfView view, PagePoint? at, Point vp, MouseButtonEventArgs e)
    {
        if (!_active) return;
        _active = false;
        double w = Math.Abs(_cur.X - _start.X), h = Math.Abs(_cur.Y - _start.Y);
        // A click (no drag) places a default-sized field.
        if (w < 4 || h < 4)
        {
            (w, h) = Kind is Core.Editing.NewFieldKind.CheckBox or Core.Editing.NewFieldKind.Radio ? (14, 14) : (180, 22);
            _cur = new PagePoint(_start.Page, _start.X + w, _start.Y + h);
        }
        var r = Geo(_page).ToPdf((float)Math.Min(_start.X, _cur.X), (float)Math.Min(_start.Y, _cur.Y), (float)w, (float)h);
        var f = Configure?.Invoke(Kind, _page, r);
        if (f != null) { Pending.Add(f); PendingChanged?.Invoke(); }
        view.InvalidateOverlay();
    }

    public override bool OnKey(PdfView view, KeyEventArgs e)
    {
        if (e.Key is Key.Back or Key.Delete && Pending.Count > 0) { Pending.RemoveAt(Pending.Count - 1); PendingChanged?.Invoke(); view.InvalidateOverlay(); return true; }
        return false;
    }

    private static readonly Brush FieldFill = Freeze(new SolidColorBrush(Color.FromArgb(50, 94, 92, 230)));
    private static readonly Pen FieldPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(94, 92, 230)), 1.5));
    private static readonly Typeface Face = new("Segoe UI");

    public override void DrawOverlay(PdfView view, DrawingContext dc)
    {
        foreach (var f in Pending)
        {
            var r = ToContent(view, f.PageIndex, f.Rect);
            dc.DrawRoundedRectangle(FieldFill, FieldPen, r, 3, 3);
            var label = new FormattedText((f.Kind switch { Core.Editing.NewFieldKind.CheckBox => "☑ ", Core.Editing.NewFieldKind.Radio => "◉ ", Core.Editing.NewFieldKind.Dropdown => "▾ ", _ => "" }) + (f.Kind == Core.Editing.NewFieldKind.Radio ? f.Group + ": " + f.Value : f.Name),
                System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 10.5, FieldPen.Brush, 1.25);
            dc.DrawText(label, new Point(r.X, Math.Max(0, r.Y - 14)));
        }
        if (_active) dc.DrawRectangle(FieldFill, FieldPen, view.ContentRect(_page, new Rect(new Point(_start.X, _start.Y), new Point(_cur.X, _cur.Y))));
    }
}
