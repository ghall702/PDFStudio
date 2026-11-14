using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Rendering;
using PdfStudio.Services;

namespace PdfStudio.Controls;

/// <summary>A point on a page: page index plus displayed coordinates in points (top-left origin).</summary>
public readonly record struct PagePoint(int Page, double X, double Y);

/// <summary>Pointer/keyboard behaviour plugged into the view (select text, pan, annotate, edit, redact…).</summary>
public interface IViewTool
{
    Cursor Cursor { get; }
    void Attach(PdfView view) { }
    void Detach(PdfView view) { }
    bool OnPointerDown(PdfView view, PagePoint? at, Point viewPoint, MouseButtonEventArgs e) => false;
    void OnPointerMove(PdfView view, PagePoint? at, Point viewPoint, MouseEventArgs e) { }
    void OnPointerUp(PdfView view, PagePoint? at, Point viewPoint, MouseButtonEventArgs e) { }
    bool OnKey(PdfView view, KeyEventArgs e) => false;
    /// <summary>Draws in content coordinates (DIP layout space).</summary>
    void DrawOverlay(PdfView view, DrawingContext dc) { }
}

public sealed class FrameStats
{
    private readonly List<double> _frames = new(4096);
    public void Add(double ms) { lock (_frames) { if (_frames.Count >= 20000) _frames.RemoveRange(0, 10000); _frames.Add(ms); } }
    public void Reset() { lock (_frames) _frames.Clear(); }
    public (int count, double avgFps, double median, double p95, double p99, double max, int over33ms) Summary()
    {
        lock (_frames)
        {
            if (_frames.Count == 0) return default;
            var s = _frames.OrderBy(x => x).ToArray();
            return (s.Length, 1000 / s.Average(), s[s.Length / 2], s[(int)(s.Length * 0.95)], s[(int)(s.Length * 0.99)], s[^1], s.Count(x => x > 33.4));
        }
    }
}

/// <summary>
/// The PDF viewport. Pages are individual visuals positioned in a layout; scrolling changes a single transform, so
/// WPF's composition thread moves already-rendered content without redrawing. Bitmaps come from the shared render
/// hub (visible first, prefetch next); until an exact bitmap exists the best cached one is scaled in its place.
/// </summary>
public sealed class PdfView : FrameworkElement
{
    private readonly VisualCollection _children;
    private readonly ContainerVisual _content = new();
    private readonly TranslateTransform _translate = new();
    private readonly ScaleTransform _liveScale = new();
    private readonly DrawingVisual _overlay = new();
    private readonly DrawingVisual _chrome = new();
    private readonly Dictionary<int, DrawingVisual> _pageVisuals = new();
    private readonly DispatcherTimer _zoomSettle;
    private readonly DispatcherTimer _scrollbarFade;

    private PdfDocument? _doc;
    private IReadOnlyList<PageInfo> _pages = Array.Empty<PageInfo>();
    private PageLayout? _layout;
    private double _offX, _offY, _targetX, _targetY;
    private bool _animating, _frameHooked;
    private TimeSpan _lastFrame;
    private double _velocity;
    private double _scrollbarOpacity;
    private bool _zoomInProgress;
    private bool _renderPlanDirty;
    private HwndSource? _hwnd;

    public RenderHub? Hub { get; set; }
    public FrameStats Frames { get; } = new();
    public IViewTool? Tool { get => _tool; set { _tool?.Detach(this); _tool = value; _tool?.Attach(this); Cursor = _tool?.Cursor ?? Cursors.Arrow; InvalidateOverlay(); } }
    private IViewTool? _tool;

    /// <summary>Search hits / selections etc. drawn by the host (content coordinates).</summary>
    public Action<DrawingContext>? HostOverlay { get; set; }

    public event EventHandler? ViewChanged;
    public event EventHandler<int>? CurrentPageChanged;

    public double WheelAnimationMs { get; set; } = 110;
    public double WheelMultiplier { get; set; } = 1.0;
    public bool SmoothScrolling { get; set; } = true;
    public bool ShowPerformanceOverlay { get; set; }
    public bool CoverAlone { get; set; } = true;

    public PdfView()
    {
        _children = new VisualCollection(this) { _content, _chrome };
        var tg = new TransformGroup();
        tg.Children.Add(_liveScale);
        tg.Children.Add(_translate);
        _content.Transform = tg;
        _content.Children.Add(_overlay);
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        IsManipulationEnabled = true;
        SnapsToDevicePixels = true;
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        _zoomSettle = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => { _zoomSettle.Stop(); _zoomInProgress = false; Rebuild(keepAnchor: true); RequestRenders(); }, Dispatcher);
        _scrollbarFade = new DispatcherTimer(TimeSpan.FromMilliseconds(900), DispatcherPriority.Background, (_, _) => { _scrollbarFade.Stop(); StartAnimation(); }, Dispatcher);
        Loaded += (_, _) => HookHorizontalWheel();
        Unloaded += (_, _) => { UnhookFrame(); _hwnd?.RemoveHook(WndProc); _hwnd = null; };
        // A collapsed view (page grid, another tab) is 0×0. Laying out at that size and anchoring from it later moved
        // the view to the wrong page or past the end, so degenerate sizes keep the last real layout.
        SizeChanged += (_, e) =>
        {
            if (!HasRealSize) return;
            Rebuild(keepAnchor: _layoutFromRealSize);
            RequestRenders();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible && HasRealSize) { UpdatePageVisuals(force: true); RequestRenders(); } };
        Background = Brushes.Transparent;
    }

    public Brush Background { get; set; }
    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    // ------------------------------------------------------------------ properties

    public PdfDocument? Document
    {
        get => _doc;
        set
        {
            if (_doc == value) return;
            if (_doc != null) { _doc.Changed -= OnDocumentChanged; Hub?.CancelAll(this); }
            _doc = value;
            if (_doc != null) _doc.Changed += OnDocumentChanged;
            _offX = _offY = _targetX = _targetY = 0;
            ClearPageVisuals();
            Rebuild(keepAnchor: false);
            RequestRenders();
        }
    }

    public ViewMode Mode { get => _mode; set { if (_mode == value) return; int p = CurrentPage; _mode = value; _anchorPage = p; Rebuild(false); ScrollToPage(p, animate: false); } }
    private ViewMode _mode = ViewMode.Continuous;
    private int _anchorPage;

    public double Zoom => _zoom;
    private double _zoom = 1;

    public enum FitMode { None, Width, Page }
    public FitMode Fit { get => _fit; set { _fit = value; Rebuild(true); RequestRenders(); } }
    private FitMode _fit = FitMode.Width;

    public PageLayout? Layout => _layout;
    public double OffsetX => _offX;
    public double OffsetY => _offY;
    public double DpiScale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    public int CurrentPage => _layout == null || _pages.Count == 0 ? 0 : _layout.CurrentPage(Viewport);

    /// <summary>Visible area in content (layout) coordinates.</summary>
    public RectD Viewport => new(_offX, _offY, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));

    // ------------------------------------------------------------------ layout

    private bool HasRealSize => ActualWidth >= 1 && ActualHeight >= 1;
    private bool _layoutFromRealSize;

    private void Rebuild(bool keepAnchor)
    {
        if (_doc == null || _doc.IsDisposed) { _layout = null; _layoutFromRealSize = false; ClearPageVisuals(); DrawChrome(); return; }
        // Hidden: keep the current layout; SizeChanged rebuilds when the view has a real size again.
        if (!HasRealSize && _layout != null && _layoutFromRealSize && _layout.PageRects.Length == _doc.Pages.Count) return;
        if (!_layoutFromRealSize) keepAnchor = false;
        // Anchor: the content point at the viewport centre (page + fraction), restored after relayout.
        (int page, double fx, double fy)? anchor = null;
        if (keepAnchor && _layout != null && _pages.Count > 0) anchor = AnchorAt(new Point(ActualWidth / 2, ActualHeight / 2));
        _pages = _doc.Pages;
        if (_pages.Count == 0) return;
        double w = Math.Max(200, ActualWidth);
        if (_fit == FitMode.Width) _zoom = PageLayout.FitWidthZoom(_pages, w, _mode);
        else if (_fit == FitMode.Page) _zoom = PageLayout.FitPageZoom(_pages, Math.Clamp(CurrentPageSafe(), 0, _pages.Count - 1), w, Math.Max(200, ActualHeight), _mode);
        _layout = PageLayout.Build(_pages, _mode, _zoom, w, Math.Clamp(_anchorPage, 0, _pages.Count - 1), CoverAlone);
        _layoutFromRealSize = HasRealSize;
        if (anchor is { } a) RestoreAnchor(a, new Point(ActualWidth / 2, ActualHeight / 2));
        ClampOffsets();
        _targetX = _offX; _targetY = _offY;
        ApplyTransform();
        UpdatePageVisuals(force: true);
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private int CurrentPageSafe() => _layout == null ? _anchorPage : CurrentPage;

    private (int page, double fx, double fy)? AnchorAt(Point viewPoint)
    {
        if (_layout == null) return null;
        double cx = viewPoint.X + _offX, cy = viewPoint.Y + _offY;
        int best = -1; double bestD = double.MaxValue;
        for (int i = 0; i < _layout.PageRects.Length; i++)
        {
            if (!_layout.IsShown(i)) continue;
            var r = _layout.PageRects[i];
            double d = cy < r.Y ? r.Y - cy : cy > r.Bottom ? cy - r.Bottom : 0;
            if (d < bestD) { bestD = d; best = i; if (d == 0) break; }
        }
        if (best < 0) return null;
        var pr = _layout.PageRects[best];
        return (best, (cx - pr.X) / pr.Width, (cy - pr.Y) / pr.Height);
    }

    private void RestoreAnchor((int page, double fx, double fy) a, Point viewPoint)
    {
        if (_layout == null || a.page >= _layout.PageRects.Length || !_layout.IsShown(a.page)) return;
        var r = _layout.PageRects[a.page];
        _offX = r.X + a.fx * r.Width - viewPoint.X;
        _offY = r.Y + a.fy * r.Height - viewPoint.Y;
    }

    private void ClampOffsets()
    {
        if (_layout == null) { _offX = _offY = 0; return; }
        _offX = Math.Clamp(_offX, 0, Math.Max(0, _layout.ExtentWidth - ActualWidth));
        _offY = Math.Clamp(_offY, 0, Math.Max(0, _layout.ExtentHeight - ActualHeight));
    }

    private double Snap(double v) { double s = DpiScale; return Math.Round(v * s) / s; }

    private void ApplyTransform()
    {
        _translate.X = -Snap(_offX);
        _translate.Y = -Snap(_offY);
    }

    // ------------------------------------------------------------------ page visuals

    private void ClearPageVisuals()
    {
        foreach (var v in _pageVisuals.Values) _content.Children.Remove(v);
        _pageVisuals.Clear();
    }

    private int _lastFirst = -1, _lastLast = -1;

    /// <summary>Adds visuals for pages entering the viewport (+ a margin), removes far ones; redraws when needed.</summary>
    private void UpdatePageVisuals(bool force)
    {
        if (_layout == null) return;
        var vp = Viewport;
        var keep = _layout.PagesIn(vp.Inflate(0, ActualHeight * 0.75)).ToList();
        int first = keep.Count > 0 ? keep[0] : -1, last = keep.Count > 0 ? keep[^1] : -1;
        if (!force && first == _lastFirst && last == _lastLast) return;
        _lastFirst = first; _lastLast = last;
        var set = keep.ToHashSet();
        foreach (var k in _pageVisuals.Keys.Where(k => !set.Contains(k)).ToList()) { _content.Children.Remove(_pageVisuals[k]); _pageVisuals.Remove(k); }
        foreach (var i in keep)
        {
            if (!_pageVisuals.TryGetValue(i, out var v))
            {
                v = new DrawingVisual();
                _pageVisuals[i] = v;
                _content.Children.Insert(Math.Max(0, _content.Children.Count - 1), v); // below the overlay
                DrawPage(i, v);
            }
            else if (force) DrawPage(i, v);
        }
        int cp = CurrentPage;
        if (cp != _lastReportedPage) { _lastReportedPage = cp; CurrentPageChanged?.Invoke(this, cp); }
        InvalidateOverlay();
    }
    private int _lastReportedPage = -1;

    private static readonly Brush Paper = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Brush Shadow1 = Freeze(new SolidColorBrush(Color.FromArgb(18, 0, 0, 0)));
    private static readonly Brush Shadow2 = Freeze(new SolidColorBrush(Color.FromArgb(10, 0, 0, 0)));
    private static readonly Pen Edge = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(28, 0, 0, 0)), 1));
    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>For benchmarks: how many visible pages show their exact bitmap, a stand-in, or nothing (white paper).</summary>
    public (int visible, int exact, int standIn, int blank) VisibleQuality()
    {
        if (_layout == null || _doc == null || Hub == null) return default;
        int vis = 0, exact = 0, stand = 0, blank = 0;
        foreach (var i in _layout.PagesIn(Viewport))
        {
            if (i >= _pages.Count) continue;
            vis++;
            var p = _pages[i];
            var plan = PlanFor(i);
            if (plan != null && plan.Tiles.All(t => Hub.Pages.Contains(t.Key))) { exact++; continue; }
            if (plan?.Backing is { } bk && Hub.Pages.Contains(bk)
                || Hub.Pages.TryGetAny(_doc.Id, p.Key, k => 0, out _, out _)
                || Hub.Thumbnails.TryGetAny(_doc.Id, p.Key, k => 0, out _, out _)) stand++;
            else blank++;
        }
        return (vis, exact, stand, blank);
    }

    private void DrawPage(int index, DrawingVisual v)
    {
        if (_layout == null || _doc == null || index >= _pages.Count) return;
        var r = _layout.PageRects[index];
        var rect = new Rect(Snap(r.X), Snap(r.Y), Snap(r.Width), Snap(r.Height));
        using var dc = v.RenderOpen();
        // Soft shadow (two offset layers; no bitmap effects, which would force software rendering).
        dc.DrawRectangle(Shadow2, null, new Rect(rect.X - 1, rect.Y + 1, rect.Width + 2, rect.Height + 3));
        dc.DrawRectangle(Shadow1, null, new Rect(rect.X, rect.Y + 1, rect.Width, rect.Height + 1.5));
        dc.DrawRectangle(Paper, null, rect);
        if (Hub == null) return;
        var p = _pages[index];
        var plan = PlanFor(index);
        bool allExact = plan != null && plan.Tiles.All(t => Hub.Pages.Contains(t.Key));
        if (!allExact)
        {
            // Stand-in: best cached whole-page bitmap of this page (any size / previous version), else a thumbnail.
            double target = rect.Width * DpiScale;
            if (Hub.Pages.TryGetAny(_doc.Id, p.Key, k => (k.Version == p.Version ? 0 : 1e6) + Math.Abs(k.FullWidth - target) + (k.FullWidth < target ? target : 0), out _, out var stand)
                || Hub.Thumbnails.TryGetAny(_doc.Id, p.Key, k => k.Version == p.Version ? -k.FullWidth : 1e6 - k.FullWidth, out _, out stand))
                dc.DrawImage(stand, rect);
        }
        if (plan != null)
        {
            if (plan.Backing is { } bk && Hub.Pages.TryGet(bk, out var backing) && !allExact) dc.DrawImage(backing, rect);
            foreach (var t in plan.Tiles)
                if (Hub.Pages.TryGet(t.Key, out var bmp))
                {
                    var d = t.Dest;
                    dc.DrawImage(bmp, new Rect(Snap(d.X), Snap(d.Y), Snap(d.X + d.Width) - Snap(d.X), Snap(d.Y + d.Height) - Snap(d.Y)));
                }
        }
        dc.DrawRectangle(null, Edge, rect);
    }

    private ViewportPlan? _plan;
    private PageDraw? PlanFor(int index) => _plan?.Pages.FirstOrDefault(p => p.PageIndex == index) ?? (_layout != null && _doc != null ? ViewportPlanner.Plan(_doc, _doc.Id, _pages, _layout, new RectD(_layout.PageRects[index].X, _layout.PageRects[index].Y, 1, 1), DpiScale, Core.Pdfium.Native.FlagAnnot).Pages.FirstOrDefault() : null);

    /// <summary>Plans the viewport and asks the hub for what's missing (visible first). Coalesced to once per frame.</summary>
    public void RequestRenders()
    {
        if (_renderPlanDirty) return;
        _renderPlanDirty = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () => { _renderPlanDirty = false; DoRequestRenders(); });
    }

    private void DoRequestRenders()
    {
        if (_doc == null || _layout == null || Hub == null || _zoomInProgress || _doc.IsDisposed) return;
        _plan = ViewportPlanner.Plan(_doc, _doc.Id, _pages, _layout, Viewport, DpiScale, Core.Pdfium.Native.FlagAnnot, _velocity);
        var wanted = _plan.Requests.Select(r => r.key).ToHashSet();
        Hub.CancelStale(this, wanted);
        foreach (var (key, prio, order) in _plan.Requests)
            Hub.Request(_doc, key, prio, order, this, false, OnRendersReady);
        foreach (var kv in _pageVisuals) DrawPage(kv.Key, kv.Value);
    }

    private void OnRendersReady()
    {
        foreach (var kv in _pageVisuals) DrawPage(kv.Key, kv.Value);
        InvalidateOverlay();
    }

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_doc == null || _doc.IsDisposed) return;
            if (e.Kind is PageChangeKind.Content or PageChangeKind.Sizes && _pages.Count == _doc.PageCount)
            {
                _pages = _doc.Pages;
                bool sizes = _layout == null || _pages.Select((p, i) => Math.Abs(p.Width * _zoom * PageLayout.DipPerPoint - _layout.PageRects[i].Width) > 0.5 && _layout.IsShown(i)).Any(x => x);
                if (sizes) Rebuild(true);
                else foreach (var kv in _pageVisuals) DrawPage(kv.Key, kv.Value);
            }
            else { ClearPageVisuals(); Rebuild(true); }
            RequestRenders();
        });
    }

    // ------------------------------------------------------------------ scrolling

    public void ScrollBy(double dx, double dy, bool animate)
    {
        if (_layout == null) return;
        if (_mode is ViewMode.SinglePage or ViewMode.TwoPage && TryFlipPage(dy)) return;
        _targetX = Math.Clamp((animate && _animating ? _targetX : _offX) + dx, 0, Math.Max(0, _layout.ExtentWidth - ActualWidth));
        _targetY = Math.Clamp((animate && _animating ? _targetY : _offY) + dy, 0, Math.Max(0, _layout.ExtentHeight - ActualHeight));
        if (!animate || !SmoothScrolling) { SetOffset(_targetX, _targetY); return; }
        StartAnimation();
    }

    private double _flipAccumulator;
    private bool TryFlipPage(double dy)
    {
        if (_layout == null) return false;
        bool atBottom = _offY >= _layout.ExtentHeight - ActualHeight - 1, atTop = _offY <= 1;
        if (dy > 0 && atBottom || dy < 0 && atTop)
        {
            _flipAccumulator += dy;
            if (Math.Abs(_flipAccumulator) > 160)
            {
                int step = _mode == ViewMode.TwoPage ? 2 : 1;
                int target = Math.Clamp(_anchorPage + Math.Sign(_flipAccumulator) * step, 0, _pages.Count - 1);
                _flipAccumulator = 0;
                if (target != _anchorPage) { _anchorPage = target; Rebuild(false); _offY = dy > 0 ? 0 : _layout.ExtentHeight; ClampOffsets(); _targetY = _offY; ApplyTransform(); UpdatePageVisuals(true); RequestRenders(); }
                return true;
            }
            return true;
        }
        _flipAccumulator = 0;
        return false;
    }

    public void SetOffset(double x, double y)
    {
        double oldY = _offY;
        _offX = x; _offY = y;
        ClampOffsets();
        _targetX = _offX; _targetY = _offY;
        _velocity = _offY - oldY;
        ApplyTransform();
        ShowScrollbars();
        UpdatePageVisuals(force: false);
        RequestRenders();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void StartAnimation()
    {
        _animating = true;
        if (_frameHooked) return;
        _frameHooked = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void UnhookFrame()
    {
        if (!_frameHooked) return;
        CompositionTarget.Rendering -= OnFrame;
        _frameHooked = false;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _lastFrame) return; // Rendering can fire more than once per frame
        double dt = _lastFrame == TimeSpan.Zero ? 16.7 : (t - _lastFrame).TotalMilliseconds;
        _lastFrame = t;
        Frames.Add(dt);
        bool moving = false;
        if (_animating)
        {
            // Exponential ease toward the target: responsive start, no long tail.
            double tau = Math.Max(16, WheelAnimationMs / 3.0);
            double k = 1 - Math.Exp(-dt / tau);
            double nx = _offX + (_targetX - _offX) * k, ny = _offY + (_targetY - _offY) * k;
            if (Math.Abs(_targetX - nx) < 0.4 && Math.Abs(_targetY - ny) < 0.4) { nx = _targetX; ny = _targetY; _animating = false; }
            _velocity = ny - _offY;
            _offX = nx; _offY = ny;
            ApplyTransform();
            UpdatePageVisuals(force: false);
            RequestRenders();
            ViewChanged?.Invoke(this, EventArgs.Empty);
            moving = _animating;
        }
        // Scrollbar fade.
        double targetOpacity = _scrollbarFade.IsEnabled || _draggingThumb ? 1 : 0;
        if (Math.Abs(_scrollbarOpacity - targetOpacity) > 0.01) { _scrollbarOpacity += (targetOpacity - _scrollbarOpacity) * (1 - Math.Exp(-dt / 90)); moving = true; }
        else _scrollbarOpacity = targetOpacity;
        DrawChrome();
        if (!moving) UnhookFrame();
    }

    public void ScrollToPage(int page, double? yPoints = null, bool animate = true)
    {
        if (_layout == null || _pages.Count == 0) return;
        page = Math.Clamp(page, 0, _pages.Count - 1);
        if (_mode is ViewMode.SinglePage or ViewMode.TwoPage && !_layout.IsShown(page))
        {
            _anchorPage = page; Rebuild(false); _offY = 0; ClampOffsets(); _targetY = 0; ApplyTransform(); UpdatePageVisuals(true); RequestRenders(); return;
        }
        var r = _layout.PageRects[page];
        double y = r.Y - 16 + (yPoints ?? 0) * _zoom * PageLayout.DipPerPoint;
        _targetY = Math.Clamp(y, 0, Math.Max(0, _layout.ExtentHeight - ActualHeight));
        _targetX = _offX;
        if (animate && SmoothScrolling && Math.Abs(_targetY - _offY) < ActualHeight * 6) StartAnimation();
        else SetOffset(_offX, _targetY);
    }

    /// <summary>Scrolls so a displayed-points rectangle on a page is visible.</summary>
    public void BringIntoView(int page, Rect pagePoints)
    {
        if (_layout == null) return;
        var r = ContentRect(page, pagePoints);
        double y = _offY;
        if (r.Top < _offY + 40) y = r.Top - 80;
        else if (r.Bottom > _offY + ActualHeight - 40) y = r.Bottom - ActualHeight + 80;
        double x = _offX;
        if (r.Left < _offX) x = r.Left - 40; else if (r.Right > _offX + ActualWidth) x = r.Right - ActualWidth + 40;
        _targetX = Math.Clamp(x, 0, Math.Max(0, _layout.ExtentWidth - ActualWidth));
        _targetY = Math.Clamp(y, 0, Math.Max(0, _layout.ExtentHeight - ActualHeight));
        StartAnimation();
    }

    // ------------------------------------------------------------------ zoom

    public void SetZoom(double zoom, Point? anchorView = null, bool settleLater = false)
    {
        if (_doc == null) return;
        zoom = Math.Clamp(zoom, 0.08, 16);
        var anchorPt = anchorView ?? new Point(ActualWidth / 2, ActualHeight / 2);
        var anchor = AnchorAt(anchorPt);
        _fit = FitMode.None;
        _zoom = zoom;
        _layout = PageLayout.Build(_pages, _mode, _zoom, Math.Max(200, ActualWidth), Math.Clamp(_anchorPage, 0, Math.Max(0, _pages.Count - 1)), CoverAlone);
        if (anchor is { } a) RestoreAnchor(a, anchorPt);
        ClampOffsets();
        _targetX = _offX; _targetY = _offY;
        ApplyTransform();
        UpdatePageVisuals(force: true);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        if (settleLater) { _zoomInProgress = true; _zoomSettle.Stop(); _zoomSettle.Start(); }
        else { _zoomInProgress = false; RequestRenders(); }
    }

    public void ZoomBy(double factor, Point? anchor = null) => SetZoom(_zoom * factor, anchor, settleLater: true);
    public void ZoomIn() => SetZoom(NextStep(_zoom, +1));
    public void ZoomOut() => SetZoom(NextStep(_zoom, -1));
    public void ActualSize() => SetZoom(1.0);
    public void FitWidth() { Fit = FitMode.Width; }
    public void FitPage() { Fit = FitMode.Page; }

    private static readonly double[] Steps = { 0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8, 12, 16 };
    private static double NextStep(double z, int dir) => dir > 0 ? Steps.FirstOrDefault(s => s > z * 1.01, 16) : Steps.LastOrDefault(s => s < z * 0.99, 0.1);

    // ------------------------------------------------------------------ hit testing / coordinates

    public PagePoint? HitPage(Point viewPoint, bool clampToNearest = false)
    {
        if (_layout == null) return null;
        double cx = viewPoint.X + _offX, cy = viewPoint.Y + _offY;
        foreach (var i in _layout.PagesIn(new RectD(cx - 1, cy - 1, 2, 2)))
        {
            var r = _layout.PageRects[i];
            if (r.Contains(cx, cy)) return new PagePoint(i, (cx - r.X) / r.Width * _pages[i].Width, (cy - r.Y) / r.Height * _pages[i].Height);
        }
        if (!clampToNearest) return null;
        var a = AnchorAt(viewPoint);
        if (a is not { } an) return null;
        return new PagePoint(an.page, Math.Clamp(an.fx, 0, 1) * _pages[an.page].Width, Math.Clamp(an.fy, 0, 1) * _pages[an.page].Height);
    }

    /// <summary>Displayed-points rect on a page → content (layout) coordinates.</summary>
    public Rect ContentRect(int page, Rect pts)
    {
        if (_layout == null || page >= _pages.Count) return Rect.Empty;
        var r = _layout.PageRects[page];
        double s = r.Width / _pages[page].Width;
        return new Rect(r.X + pts.X * s, r.Y + pts.Y * s, pts.Width * s, pts.Height * s);
    }

    /// <summary>Displayed-points rect on a page → view coordinates (for positioning WPF editors over the page).</summary>
    public Rect ViewRect(int page, Rect pts) { var c = ContentRect(page, pts); return c.IsEmpty ? c : new Rect(c.X - _offX, c.Y - _offY, c.Width, c.Height); }

    public double PointsToDip(int page) => _layout == null ? 1 : _layout.PageRects[page].Width / _pages[page].Width;

    public void InvalidateOverlay()
    {
        using var dc = _overlay.RenderOpen();
        HostOverlay?.Invoke(dc);
        _tool?.DrawOverlay(this, dc);
    }

    // ------------------------------------------------------------------ chrome (scrollbars, perf HUD)

    private Rect _thumbRect;
    private bool _draggingThumb;
    private double _dragStartY, _dragStartOff;

    private void ShowScrollbars()
    {
        _scrollbarFade.Stop(); _scrollbarFade.Start();
        if (_scrollbarOpacity < 1) StartAnimation(); else DrawChrome();
    }

    private void DrawChrome()
    {
        using var dc = _chrome.RenderOpen();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // hit-test surface not needed
        if (_layout != null && _layout.ExtentHeight > ActualHeight + 1 && _scrollbarOpacity > 0.01)
        {
            double h = ActualHeight - 8, thumbH = Math.Max(36, h * ActualHeight / _layout.ExtentHeight);
            double y = 4 + (h - thumbH) * (_offY / Math.Max(1, _layout.ExtentHeight - ActualHeight));
            _thumbRect = new Rect(ActualWidth - 11, y, 7, thumbH);
            var b = new SolidColorBrush(Color.FromArgb((byte)(130 * _scrollbarOpacity), 60, 60, 64));
            dc.DrawRoundedRectangle(b, null, _thumbRect, 3.5, 3.5);
        }
        else _thumbRect = Rect.Empty;
        if (ShowPerformanceOverlay)
        {
            var s = Frames.Summary();
            var text = $"{s.avgFps:0} fps  p95 {s.p95:0.0} ms  max {s.max:0} ms\nzoom {_zoom:P0}  cache {Hub?.Pages.Bytes / 1048576 ?? 0} MB  queue {Hub?.Scheduler.QueueLength ?? 0}";
            var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Consolas"), 11, Brushes.White, DpiScale);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), null, new Rect(8, 8, ft.Width + 12, ft.Height + 8), 5, 5);
            dc.DrawText(ft, new Point(14, 12));
        }
    }

    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight));

    // ------------------------------------------------------------------ input

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_layout == null) return;
        e.Handled = true;
        bool notch = e.Delta % 120 == 0; // classic wheel; precision touchpads/hi-res wheels send smaller deltas
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            double factor = Math.Exp(e.Delta / 120.0 * (notch ? 0.18 : 0.12));
            ZoomBy(factor, e.GetPosition(this));
            return;
        }
        double lines = SystemParameters.WheelScrollLines <= 0 ? 3 : SystemParameters.WheelScrollLines;
        double amount = -e.Delta / 120.0 * lines * 19 * WheelMultiplier; // ≈ 57 DIP per notch at 3 lines
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ScrollBy(amount, 0, notch);
        else ScrollBy(0, amount, notch);
    }

    private void HookHorizontalWheel()
    {
        if (PresentationSource.FromVisual(this) is HwndSource src && _hwnd == null) { _hwnd = src; src.AddHook(WndProc); }
    }

    private const int WM_MOUSEHWHEEL = 0x020E;
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL && IsMouseOver)
        {
            int delta = (short)((long)wParam >> 16 & 0xFFFF);
            ScrollBy(delta / 120.0 * 57 * WheelMultiplier, 0, delta % 120 == 0);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private Point _panStart;
    private double _panOffX, _panOffY;
    private bool _panning;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var p = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Left && _thumbRect.Contains(p) || e.ChangedButton == MouseButton.Left && p.X > ActualWidth - 14 && !_thumbRect.IsEmpty)
        {
            _draggingThumb = true; _dragStartY = p.Y; _dragStartOff = _offY;
            if (!_thumbRect.Contains(p) && _layout != null) { double frac = p.Y / ActualHeight; SetOffset(_offX, frac * (_layout.ExtentHeight - ActualHeight)); _dragStartOff = _offY; }
            CaptureMouse(); e.Handled = true; return;
        }
        if (e.ChangedButton == MouseButton.Middle || e.ChangedButton == MouseButton.Left && Keyboard.IsKeyDown(Key.Space))
        {
            StartPan(p); e.Handled = true; return;
        }
        if (_tool != null && _tool.OnPointerDown(this, HitPage(p), p, e)) { e.Handled = true; CaptureMouse(); }
    }

    public void StartPan(Point p) { _panning = true; _panStart = p; _panOffX = _offX; _panOffY = _offY; Cursor = Cursors.SizeAll; CaptureMouse(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_draggingThumb && _layout != null)
        {
            double h = ActualHeight - 8, thumbH = _thumbRect.Height;
            double ratio = (_layout.ExtentHeight - ActualHeight) / Math.Max(1, h - thumbH);
            SetOffset(_offX, _dragStartOff + (p.Y - _dragStartY) * ratio);
            return;
        }
        if (_panning) { SetOffset(_panOffX - (p.X - _panStart.X), _panOffY - (p.Y - _panStart.Y)); return; }
        if (p.X > ActualWidth - 16) ShowScrollbars();
        _tool?.OnPointerMove(this, HitPage(p, IsMouseCaptured), p, e);
        if (!IsMouseCaptured && AutoScrollWhileDragging(p)) { }
    }

    private bool AutoScrollWhileDragging(Point p) => false;

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        var p = e.GetPosition(this);
        if (_draggingThumb) { _draggingThumb = false; ReleaseMouseCapture(); ShowScrollbars(); return; }
        if (_panning) { _panning = false; Cursor = _tool?.Cursor ?? Cursors.Arrow; ReleaseMouseCapture(); return; }
        _tool?.OnPointerUp(this, HitPage(p, true), p, e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_tool != null && _tool.OnKey(this, e)) { e.Handled = true; return; }
        double line = 60, page = ActualHeight * 0.9;
        bool single = _mode is ViewMode.SinglePage or ViewMode.TwoPage;
        switch (e.Key)
        {
            case Key.Down: ScrollBy(0, line, true); break;
            case Key.Up: ScrollBy(0, -line, true); break;
            case Key.Left: if (single) ScrollToPage(_anchorPage - (_mode == ViewMode.TwoPage ? 2 : 1)); else ScrollBy(-line, 0, true); break;
            case Key.Right: if (single) ScrollToPage(_anchorPage + (_mode == ViewMode.TwoPage ? 2 : 1)); else ScrollBy(line, 0, true); break;
            case Key.PageDown: if (single) ScrollToPage(_anchorPage + 1); else ScrollBy(0, page, true); break;
            case Key.PageUp: if (single) ScrollToPage(_anchorPage - 1); else ScrollBy(0, -page, true); break;
            case Key.Space: ScrollBy(0, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -page : page, true); break;
            case Key.Home: ScrollToPage(0, animate: false); break;
            case Key.End: ScrollToPage(_pages.Count - 1, animate: false); break;
            default: return;
        }
        e.Handled = true;
    }

    // Touch: one finger pans with inertia, two fingers pinch-zoom around their centre.
    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
        e.Handled = true;
    }

    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        var d = e.DeltaManipulation;
        if (Math.Abs(d.Scale.X - 1) > 0.001) ZoomBy(d.Scale.X, e.ManipulationOrigin);
        SetOffset(_offX - d.Translation.X, _offY - d.Translation.Y);
        e.Handled = true;
    }

    protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e)
    {
        e.TranslationBehavior.DesiredDeceleration = 10.0 * 96.0 / (1000.0 * 1000.0);
        e.Handled = true;
    }
}
