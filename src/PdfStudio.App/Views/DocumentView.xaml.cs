using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PdfStudio.Controls;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Rendering;
using PdfStudio.Dialogs;
using PdfStudio.Infrastructure;
using PdfStudio.Services;
using PdfStudio.ViewModels;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PdfStudio.Views;

/// <summary>An open document: toolbars, thumbnail sidebar, viewer / page grid, inspector and Ask Copilot.</summary>
public partial class DocumentView : UserControl, IEditorHost
{
    private readonly MainWindow _main;
    public DocumentTab Tab { get; }
    public PdfDocument Document => Tab.Document;
    private readonly SelectTool _select;
    private readonly EditTool _edit;
    private readonly RedactTool _redact;
    private readonly MeasureTool _measure;
    private readonly FieldTool _fields;
    private readonly AnnotateTool _annotate;
    private ToggleButton? _gridToggle, _sidebarToggle, _copilotToggle;
    private ComboBox _zoomBox = null!;
    private readonly Dictionary<DocumentMode, ToggleButton> _modeButtons = new();
    private int _pendingPage = -1;

    public DocumentView(MainWindow main, DocumentTab tab)
    {
        InitializeComponent();
        _main = main;
        Tab = tab;
        _select = new SelectTool(this);
        _edit = new EditTool(this);
        _redact = new RedactTool(this);
        _measure = new MeasureTool(this);
        _fields = new FieldTool(this) { Configure = ConfigureNewField };
        _fields.PendingChanged += () => { if (Tab.Mode == DocumentMode.Forms) BuildSubToolbar(); };
        _annotate = new AnnotateTool(this, AnnotationTool.Highlight);
        var s = AppServices.Settings;
        View.Hub = Grid.Hub = Thumbs.Hub = AppServices.Hub;
        View.SmoothScrolling = s.SmoothScrolling && !s.ReduceMotion;
        View.WheelAnimationMs = s.WheelAnimationMs;
        View.WheelMultiplier = s.WheelScrollMultiplier;
        View.ShowPerformanceOverlay = s.ShowPerformanceOverlay;
        View.CoverAlone = s.TwoPageCoverAlone;
        View.Background = (Brush)FindResource("ViewerBg");
        View.Mode = s.ViewMode switch { Core.Services.DefaultViewMode.SinglePage => ViewMode.SinglePage, Core.Services.DefaultViewMode.TwoPage => ViewMode.TwoPage, Core.Services.DefaultViewMode.TwoPageContinuous => ViewMode.TwoPageContinuous, _ => ViewMode.Continuous };
        View.Fit = s.Zoom == Core.Services.DefaultZoom.FitPage ? PdfView.FitMode.Page : s.Zoom == Core.Services.DefaultZoom.ActualSize ? PdfView.FitMode.None : PdfView.FitMode.Width;
        View.Document = Document;
        View.Tool = _select;
        View.HostOverlay = DrawHostOverlay;
        View.ViewChanged += (_, _) => { UpdateZoomBox(); PositionEditors(); };
        View.CurrentPageChanged += (_, p) => OnCurrentPage(p);
        Grid.Document = Document;
        Thumbs.Document = Document;
        Thumbs.PageActivated += (_, p) => View.ScrollToPage(p);
        Thumbs.SelectionChanged += (_, _) => { if (Thumbs.Selection.Count == 1 && Mouse.LeftButton == MouseButtonState.Pressed) View.ScrollToPage(Thumbs.Selection.First()); };
        Grid.PageActivated += (_, p) => { SetGrid(false); View.ScrollToPage(p, animate: false); };
        foreach (var g in new[] { Grid, Thumbs })
        {
            g.MoveRequested += (pages, at) => Try("Move pages", () => { var ni = Document.MovePages(pages, at); g.Selection.Clear(); foreach (var i in ni) g.Selection.Add(i); });
            g.FilesDropped += (files, at) => _ = InsertFilesAsync(files, at);
            g.PagesDropped += (payload, at, copy) => Try("Insert pages", () => Document.InsertPagesFrom(payload.Source, payload.Pages, at, "Insert Pages"));
            g.ExportForDrag = pages => ExportPagesForDrag(pages);
            g.ContextMenuRequested = p => ShowGridMenu(g, p);
        }
        Drop += (_, e) =>
        {
            if (e.Handled || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            e.Handled = true;
            if (Tab.Mode == DocumentMode.Pages) _ = InsertFilesAsync(files, Document.PageCount);
            else _ = _main.OpenFilesAsync(files);
        };
        BuildToolbars();
        SetMode(DocumentMode.Read);
        UpdateSidebar();
        UpdateRightPanel();
        PreviewKeyDown += OnKeys;
        Document.Undo.StateChanged += (_, _) => Dispatcher.BeginInvoke(() => { CommandManager.InvalidateRequerySuggested(); _edit.Invalidate(); });
    }

    public void Activated() { View.Focus(); }
    public void Detach() { View.Document = null; Grid.Document = null; Thumbs.Document = null; }

    public void GoToPageWhenReady(int page) { _pendingPage = page; Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { if (_pendingPage >= 0) View.ScrollToPage(_pendingPage, animate: false); _pendingPage = -1; }); }

    private void OnCurrentPage(int p)
    {
        Tab.CurrentPage = p;
        Thumbs.CurrentPage = p;
        Thumbs.EnsureVisible(p);
        PagePillText.Text = $"{p + 1} of {Document.PageCount}";
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1700))));
        PagePill.BeginAnimation(OpacityProperty, a);
    }

    // ------------------------------------------------------------------ toolbars

    private Button IconButton(string glyph, string tip, Action click, Panel into, double size = 16)
    {
        var b = new Button { Style = (Style)FindResource("ToolbarButton"), Content = glyph, FontSize = size, ToolTip = tip };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => click();
        into.Children.Add(b);
        return b;
    }

    private ToggleButton IconToggle(string glyph, string tip, Action<bool> toggled, Panel into, bool initial = false)
    {
        var b = new ToggleButton { Style = (Style)FindResource("ToolbarButton"), Content = glyph, ToolTip = tip, IsChecked = initial };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => toggled(b.IsChecked == true);
        into.Children.Add(b);
        return b;
    }

    /// <summary>The “i ♡ tools” toolbar button (shared look with the Home screen).</summary>
    public static Button ToolsButton(Action click)
    {
        var text = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        text.Inlines.Add(new System.Windows.Documents.Run("i "));
        text.Inlines.Add(new System.Windows.Documents.Run("♥") { Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x50)) });
        text.Inlines.Add(new System.Windows.Documents.Run(" tools"));
        var b = new Button
        {
            Content = new Border { CornerRadius = new CornerRadius(8), BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), BorderThickness = new Thickness(1), Padding = new Thickness(10, 3, 10, 4), Child = text },
            Style = (Style)Application.Current.FindResource("ToolbarButton"), ToolTip = "i ♡ tools — every PDF tool (Ctrl+T)", Margin = new Thickness(2, 0, 2, 0),
        };
        System.Windows.Automation.AutomationProperties.SetName(b, "i love tools");
        b.Click += (_, _) => click();
        return b;
    }

    private static Separator Sep() => new() { Width = 1, Margin = new Thickness(8, 10, 8, 10), Background = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)) };

    private void BuildToolbars()
    {
        _sidebarToggle = IconToggle(Glyphs.Sidebar, "Sidebar (Ctrl+Alt+S)", on => { Tab.SidebarOpen = on; UpdateSidebar(); }, LeftTools, Tab.SidebarOpen);
        _gridToggle = IconToggle(Glyphs.Grid, "Page thumbnails (Ctrl+Alt+G)", on => SetGrid(on), LeftTools);
        var viewMenu = IconButton(Glyphs.Reader, "View mode", () => { }, LeftTools);
        viewMenu.Click += (_, _) => ShowViewMenu(viewMenu);
        LeftTools.Children.Add(Sep());
        _zoomBox = new ComboBox { Width = 92, IsEditable = true, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Zoom" };
        foreach (var z in new[] { "Fit width", "Fit page", "50%", "75%", "100%", "125%", "150%", "200%", "300%", "400%" }) _zoomBox.Items.Add(z);
        _zoomBox.SelectionChanged += (_, _) => { if (_zoomBox.SelectedItem is string sv) ApplyZoomText(sv); };
        _zoomBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyZoomText(_zoomBox.Text); View.Focus(); } };
        LeftTools.Children.Add(_zoomBox);
        IconButton(Glyphs.ZoomOut, "Zoom out (Ctrl+−)", () => View.ZoomOut(), LeftTools);
        IconButton(Glyphs.ZoomIn, "Zoom in (Ctrl++)", () => View.ZoomIn(), LeftTools);

        void Mode(DocumentMode m, string glyph, string tip) { var t = IconToggle(glyph, tip, on => SetMode(on ? m : DocumentMode.Read), ModeTools); _modeButtons[m] = t; }
        Mode(DocumentMode.Annotate, Glyphs.Highlight, "Annotate");
        Mode(DocumentMode.Edit, Glyphs.Text, "Edit text and images");
        Mode(DocumentMode.Pages, Glyphs.Page, "Organise pages");
        Mode(DocumentMode.Forms, Glyphs.Form, "Fill form");
        Mode(DocumentMode.Sign, Glyphs.Signature, "Sign");
        Mode(DocumentMode.Redact, Glyphs.Redact, "Redact");
        Mode(DocumentMode.Measure, Glyphs.Ruler, "Measure");
        ModeTools.Children.Add(Sep());
        ModeTools.Children.Add(ToolsButton(() => _main.OpenToolsDashboard()));

        IconButton(Glyphs.Undo, "Undo (Ctrl+Z)", Undo, RightTools);
        IconButton(Glyphs.Redo, "Redo (Ctrl+Y)", Redo, RightTools);
        RightTools.Children.Add(Sep());
        var save = new Button { Content = "Save", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(16, 5, 16, 5), Margin = new Thickness(4, 0, 8, 0), ToolTip = "Save (Ctrl+S)" };
        save.Click += async (_, _) => await SaveAsync();
        RightTools.Children.Add(save);
        IconButton(Glyphs.Print, "Print (Ctrl+P)", () => Print(), RightTools);
        var share = IconButton(Glyphs.Share, "Export and share", () => { }, RightTools);
        share.Click += (_, _) => ShowExportMenu(share);
        _copilotToggle = IconToggle("", "Ask Copilot", on => { Tab.CopilotOpen = on; UpdateRightPanel(); }, RightTools);
        _copilotToggle.Content = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(196, 160, 255)), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(9), Padding = new Thickness(5, 0, 5, 1), Child = new TextBlock { Text = "ai", FontSize = 13, FontWeight = FontWeights.SemiBold } };
        IconButton(Glyphs.Search, "Find (Ctrl+F)", OpenSearch, RightTools);
    }

    private void ApplyZoomText(string t)
    {
        t = t.Trim();
        if (t.StartsWith("Fit w", StringComparison.OrdinalIgnoreCase)) View.FitWidth();
        else if (t.StartsWith("Fit p", StringComparison.OrdinalIgnoreCase)) View.FitPage();
        else if (double.TryParse(t.TrimEnd('%'), out var v) && v > 0) View.SetZoom(v / 100);
    }

    private bool _updatingZoom;
    private void UpdateZoomBox()
    {
        if (_updatingZoom || _zoomBox.IsKeyboardFocusWithin) return;
        _updatingZoom = true;
        _zoomBox.Text = $"{View.Zoom * 100:0}%";
        _updatingZoom = false;
    }

    private void ShowViewMenu(FrameworkElement anchor)
    {
        var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Item(string text, ViewMode mode) { var mi = new MenuItem { Header = text, IsCheckable = true, IsChecked = View.Mode == mode }; mi.Click += (_, _) => { View.Mode = mode; Tab.ViewMode = mode; }; m.Items.Add(mi); }
        Item("Continuous scroll", ViewMode.Continuous);
        Item("Single page", ViewMode.SinglePage);
        Item("Two pages", ViewMode.TwoPage);
        Item("Two pages, continuous", ViewMode.TwoPageContinuous);
        m.Items.Add(new Separator());
        void Cmd(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        Cmd("Fit width", View.FitWidth);
        Cmd("Fit page", View.FitPage);
        Cmd("Actual size", View.ActualSize);
        m.Items.Add(new Separator());
        var perf = new MenuItem { Header = "Performance overlay", IsCheckable = true, IsChecked = View.ShowPerformanceOverlay };
        perf.Click += (_, _) => { View.ShowPerformanceOverlay = perf.IsChecked; View.InvalidateOverlay(); };
        m.Items.Add(perf);
        m.IsOpen = true;
    }

    private void SetGrid(bool on)
    {
        if (on) SetMode(DocumentMode.Pages);
        else if (Tab.Mode == DocumentMode.Pages) SetMode(DocumentMode.Read);
    }

    private bool _signatureWarningShown;

    public void SetMode(DocumentMode mode)
    {
        if (mode is not (DocumentMode.Read or DocumentMode.Measure) && !_signatureWarningShown && AppServices.Settings.WarnBeforeInvalidatingSignatures
            && Document.SignatureCount is var sigs && sigs > 0)
        {
            _signatureWarningShown = true;
            if (!Ui.Confirm("This document is digitally signed", $"It has {sigs} digital signature{(sigs == 1 ? "" : "s")}. Changing and saving it will invalidate {(sigs == 1 ? "it" : "them")}. You can save your changes as a new copy to keep the signed original.", "Edit anyway"))
            { foreach (var (m, b) in _modeButtons) b.IsChecked = m == Tab.Mode; return; }
        }
        CommitTextEdit();
        Tab.Mode = mode;
        foreach (var (m, b) in _modeButtons) b.IsChecked = m == mode;
        bool grid = mode == DocumentMode.Pages;
        _gridToggle!.IsChecked = grid;
        Grid.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        View.Visibility = grid ? Visibility.Collapsed : Visibility.Visible;
        if (grid) { Grid.Relayout(); Grid.Select(Math.Clamp(View.CurrentPage, 0, Math.Max(0, Document.PageCount - 1))); Grid.Focus(); }
        View.Tool = mode switch
        {
            DocumentMode.Annotate => _annotate,
            DocumentMode.Edit => _edit,
            DocumentMode.Redact => _redact,
            DocumentMode.Measure => _measure,
            DocumentMode.Sign => _annotate,
            _ => _select,
        };
        if (mode == DocumentMode.Sign) _annotate.Kind = AnnotationTool.Stamp;
        ClearForms();
        if (mode == DocumentMode.Forms) ShowForms();
        BuildSubToolbar();
        UpdateRightPanel();
    }

    private void BuildSubToolbar()
    {
        SubTools.Children.Clear();
        ToggleButton? first = null;
        ButtonBase Sub(string glyph, string text, Action click, bool toggle = false, string? group = null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            ButtonBase b = toggle ? new RadioButton { GroupName = group ?? "sub", Style = (Style)FindResource("SubToolbarButton"), Content = content } : new Button { Style = (Style)FindResource("SubToolbarButton"), Content = content };
            System.Windows.Automation.AutomationProperties.SetName(b, text);
            b.Click += (_, _) => click();
            SubTools.Children.Add(b);
            if (toggle && first == null) first = (ToggleButton)b;
            return b;
        }
        void Annot(string glyph, string text, AnnotationTool k) { var b = (RadioButton)Sub(glyph, text, () => { _annotate.Kind = k; View.Tool = null; View.Tool = _annotate; }, true); if (_annotate.Kind == k) b.IsChecked = true; }
        switch (Tab.Mode)
        {
            case DocumentMode.Annotate:
                Annot(Glyphs.Highlight, "Highlight", AnnotationTool.Highlight);
                Annot(Glyphs.Underline, "Underline", AnnotationTool.Underline);
                Annot(Glyphs.Strike, "Strikethrough", AnnotationTool.StrikeOut);
                Annot(Glyphs.Draw, "Draw", AnnotationTool.Ink);
                Annot(Glyphs.Text, "Text box", AnnotationTool.TextBox);
                Annot(Glyphs.Comment, "Comment", AnnotationTool.Note);
                Annot("", "Rectangle", AnnotationTool.Rectangle);
                Annot("", "Ellipse", AnnotationTool.Ellipse);
                Annot("", "Line", AnnotationTool.Line);
                Annot(Glyphs.Link, "Link", AnnotationTool.Link);
                Annot(Glyphs.Strike, "Redline", AnnotationTool.Redline);
                Sub(Glyphs.Stamp, "Stamp", PickStamp);
                SubTools.Children.Add(ColorSwatches());
                break;
            case DocumentMode.Edit:
                var t = (RadioButton)Sub(Glyphs.Text, "Text", () => { _edit.Mode = EditTool.Target.TextOnly; _edit.Invalidate(); }, true, "edit");
                Sub(Glyphs.Image, "Image", () => { _edit.Mode = EditTool.Target.ImagesOnly; _edit.Invalidate(); }, true, "edit");
                var both = (RadioButton)Sub(Glyphs.Select, "Text & Images", () => { _edit.Mode = EditTool.Target.TextAndImages; _edit.Invalidate(); }, true, "edit");
                if (_edit.Mode == EditTool.Target.TextOnly) t.IsChecked = true; else both.IsChecked = true;
                SubTools.Children.Add(new Separator { Width = 1, Margin = new Thickness(8, 10, 8, 10) });
                Sub(Glyphs.Add, "Add Text", AddTextHere);
                Sub(Glyphs.Image, "Add Image", () => _ = AddImageAsync());
                Sub(Glyphs.Link, "Link", () => { _annotate.Kind = AnnotationTool.Link; View.Tool = _annotate; SetStatus("Drag a rectangle over the area that should become a link."); });
                Sub(Glyphs.Redact, "Redact", () => SetMode(DocumentMode.Redact));
                break;
            case DocumentMode.Pages:
                Sub(Glyphs.Insert, "Insert page", InsertBlank);
                Sub(Glyphs.Append, "Append file", () => _ = AppendFileAsync());
                Sub(Glyphs.Rotate, "Rotate", () => PageOp("Rotate", p => Document.RotatePages(p, 1)));
                Sub(Glyphs.Copy, "Copy", CopyPages);
                Sub(Glyphs.Paste, "Paste", PastePages);
                Sub(Glyphs.Extract, "Extract", () => _ = ExtractAsync());
                Sub(Glyphs.Duplicate, "Duplicate", () => PageOp("Duplicate", p => Document.DuplicatePages(p)));
                Sub(Glyphs.Reverse, "Reverse", () => PageOp("Reverse", p => Document.ReversePages(p.Count > 1 ? p : null)));
                Sub(Glyphs.Split, "Split", () => _ = _main.Tools.RunAsync("split"));
                Sub(Glyphs.Crop, "Resize", () => _ = _main.Tools.RunAsync("resize"));
                var del = Sub(Glyphs.Delete, "Delete", DeletePages);
                ((Button)del).Foreground = (Brush)FindResource("Danger");
                break;
            case DocumentMode.Forms:
            {
                var fill = (RadioButton)Sub(Glyphs.Edit, Document.HasForms ? "Fill" : "Fill (no fields yet)", () => View.Tool = _select, true, "form");
                if (View.Tool != _fields) fill.IsChecked = true;
                void Field(string glyph, string text, Core.Editing.NewFieldKind k)
                {
                    var b = (RadioButton)Sub(glyph, text, () => { _fields.Kind = k; View.Tool = _fields; SetStatus($"Drag on the page to place a {text.ToLowerInvariant()} (or click for a default size). Backspace removes the last one."); }, true, "form");
                    if (View.Tool == _fields && _fields.Kind == k) b.IsChecked = true;
                }
                SubTools.Children.Add(new Separator { Width = 1, Margin = new Thickness(8, 10, 8, 10) });
                Sub("\uE721", "Detect fields", DetectFormFields);
                Field(Glyphs.Text, "Text field", Core.Editing.NewFieldKind.Text);
                Field(Glyphs.Check, "Check box", Core.Editing.NewFieldKind.CheckBox);
                Field("\uECCB", "Radio button", Core.Editing.NewFieldKind.Radio);
                Field(Glyphs.ChevronDown, "Drop-down", Core.Editing.NewFieldKind.Dropdown);
                if (_fields.Pending.Count > 0)
                {
                    var create = Sub(Glyphs.Form, $"Create fillable PDF ({_fields.Pending.Count})", () => _ = CreateFillableAsync());
                    ((Button)create).FontWeight = FontWeights.SemiBold;
                    Sub(Glyphs.Close, "Clear", () => { _fields.Pending.Clear(); View.InvalidateOverlay(); BuildSubToolbar(); });
                }
                if (Document.HasForms) { Sub(Glyphs.Check, "Flatten form", () => { if (Ui.Confirm("Flatten form?", "Fields become ordinary page content and can no longer be edited.")) { Document.FlattenPages(Enumerable.Range(0, Document.PageCount).ToList()); ClearForms(); } }); }
                break;
            }
            case DocumentMode.Sign:
                Sub(Glyphs.Signature, "Create signature", () => CreateSignature());
                foreach (var sig in SignatureStore.All())
                {
                    var bytes = sig;
                    var img = new Image { Source = WpfBitmaps.FromEncoded(bytes, 200), Height = 28, Margin = new Thickness(2) };
                    var b = new Button { Style = (Style)FindResource("SubToolbarButton"), Content = img, ToolTip = "Click, then click on the page to place. Right-click to delete." };
                    b.Click += (_, _) => { _pendingStamp = bytes; SetStatus("Click on the page where the signature should go."); };
                    b.MouseRightButtonUp += (_, e) => { e.Handled = true; if (Ui.Confirm("Delete signature?", "This saved signature will be removed from this PC.", "Delete")) { SignatureStore.Delete(bytes); BuildSubToolbar(); } };
                    SubTools.Children.Add(b);
                }
                break;
            case DocumentMode.Redact:
                Sub(Glyphs.Redact, "Mark area", () => View.Tool = _redact);
                Sub(Glyphs.Search, "Search & mark", SearchAndMark);
                var apply = Sub(Glyphs.Check, "Apply redactions", ApplyRedactions);
                ((Button)apply).FontWeight = FontWeights.SemiBold;
                Sub(Glyphs.Page, "Redact by flattening page", FlattenRedact);
                SubTools.Children.Add(Ui.Text("  Redaction removes the underlying text, images and graphics permanently.", 12, secondary: true));
                break;
            case DocumentMode.Measure:
                var units = new ComboBox { ItemsSource = new[] { "mm", "cm", "in", "pt" }, SelectedItem = _measure.Unit, Width = 70, Margin = new Thickness(6, 0, 6, 0) };
                units.SelectionChanged += (_, _) => _measure.Unit = (string)units.SelectedItem;
                SubTools.Children.Add(Ui.Text("Units ", 13));
                SubTools.Children.Add(units);
                Sub(Glyphs.Ruler, "Set scale…", () => { var v = Ui.Prompt("Scale", "Real-world units per drawing unit (e.g. 100 for a 1:100 plan)", _measure.ScaleFactor.ToString()); if (double.TryParse(v, out var f) && f > 0) _measure.ScaleFactor = f; });
                SubTools.Children.Add(Ui.Text("  Drag on the page to measure a distance.", 12.5, secondary: true));
                break;
            default:
                SubTools.Children.Add(Ui.Text($"{Document.PageCount} pages", 13, secondary: true));
                Sub(Glyphs.Highlight, "Highlight", () => { _annotate.Kind = AnnotationTool.Highlight; SetMode(DocumentMode.Annotate); });
                Sub(Glyphs.Text, "Edit", () => SetMode(DocumentMode.Edit));
                Sub(Glyphs.Ocr, "Recognise Text", () => _ = _main.Tools.RunAsync("ocr"));
                Sub(Glyphs.Compress, "Compress", () => _ = _main.Tools.RunAsync("compress"));
                Sub(Glyphs.Sparkle, "Ask Copilot", () => { _copilotToggle!.IsChecked = true; Tab.CopilotOpen = true; UpdateRightPanel(); });
                break;
        }
    }

    // Markup colour + stroke.
    private (byte R, byte G, byte B) _color = (255, 196, 0);
    private float _stroke = 2;
    public (byte R, byte G, byte B) MarkupColor => _color;
    public float StrokeWidth => _stroke;

    private FrameworkElement ColorSwatches()
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var hex in new[] { "#FFC400", "#34C759", "#0A84FF", "#FF375F", "#AF52DE", "#1D1D1F" })
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var b = new Button { Width = 20, Height = 20, Margin = new Thickness(3, 0, 3, 0), Padding = new Thickness(0), MinHeight = 0, Background = new SolidColorBrush(c), BorderThickness = new Thickness(0), ToolTip = hex };
            b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'><Ellipse Fill='{TemplateBinding Background}' Stroke='#40000000' StrokeThickness='1'/></ControlTemplate>");
            b.Click += (_, _) => _color = (c.R, c.G, c.B);
            sp.Children.Add(b);
        }
        var width = new ComboBox { ItemsSource = new[] { "1 pt", "2 pt", "3 pt", "5 pt", "8 pt" }, SelectedIndex = 1, Width = 70, Margin = new Thickness(10, 0, 0, 0), ToolTip = "Line width" };
        width.SelectionChanged += (_, _) => _stroke = float.Parse(((string)width.SelectedItem).Split(' ')[0]);
        sp.Children.Add(width);
        return sp;
    }

    private void UpdateSidebar()
    {
        bool on = Tab.SidebarOpen && ActualWidth is 0 or > 700;
        LeftColumn.Width = new GridLength(on ? 200 : 0);
        LeftPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _sidebarToggle!.IsChecked = Tab.SidebarOpen;
    }

    private void SideTab_Checked(object s, RoutedEventArgs e)
    {
        if (Thumbs == null) return;
        Thumbs.Visibility = SideThumbs.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Outline.Visibility = SideOutline.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Notes.Visibility = SideNotes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (SideOutline.IsChecked == true) LoadOutline();
        if (SideNotes.IsChecked == true) LoadNotes();
    }

    private void LoadOutline()
    {
        Outline.Items.Clear();
        List<OutlineItem> items;
        try { items = Document.GetOutline(); } catch { items = new(); }
        if (items.Count == 0) { Outline.Items.Add(new TreeViewItem { Header = "This document has no bookmarks.", IsEnabled = false }); return; }
        void Add(ItemsControl parent, IEnumerable<OutlineItem> list)
        {
            foreach (var o in list)
            {
                var ti = new TreeViewItem { Header = new TextBlock { Text = o.Title, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("TextPrimary") }, Tag = o };
                ti.Selected += (_, e) => { e.Handled = true; if (o.PageIndex >= 0) View.ScrollToPage(o.PageIndex, o.Y.HasValue ? Document.GetGeometry(o.PageIndex).ToDisplay(0, o.Y.Value).dy : null); else if (o.Uri != null) OpenUri(o.Uri); };
                parent.Items.Add(ti);
                Add(ti, o.Children);
            }
        }
        Add(Outline, items);
    }

    private void LoadNotes()
    {
        Notes.Items.Clear();
        Task.Run(() =>
        {
            var all = new List<(int page, AnnotationInfo a)>();
            for (int p = 0; p < Document.PageCount && all.Count < 2000; p++)
                foreach (var a in AnnotationEditor.List(Document, p).Where(a => a.Subtype is not (Core.Pdfium.Native.AnnotLink or Core.Pdfium.Native.AnnotWidget or Core.Pdfium.Native.AnnotPopup))) all.Add((p, a));
            return all;
        }).ContinueWith(t => Dispatcher.Invoke(() =>
        {
            if (t.Result.Count == 0) { Notes.Items.Add(new ListBoxItem { Content = Ui.Text("No comments or markup yet.", 12.5, secondary: true), IsEnabled = false }); return; }
            foreach (var (page, a) in t.Result)
            {
                var sp = new StackPanel { Margin = new Thickness(4) };
                sp.Children.Add(Ui.Text($"{a.Kind} · page {page + 1}", 11.5, true));
                if (!string.IsNullOrWhiteSpace(a.Contents)) sp.Children.Add(Ui.Text(a.Contents, 12.5));
                var item = new ListBoxItem { Content = sp, Tag = (page, a) };
                item.MouseDoubleClick += (_, _) => { var g = Document.GetGeometry(page); var (x, y, w, h) = g.ToDisplay(a.Rect); View.BringIntoView(page, new Rect(x, y, w, h)); };
                var menu = new ContextMenu();
                var del = new MenuItem { Header = "Delete" }; del.Click += (_, _) => { AnnotationEditor.Delete(Document, page, a.Index); LoadNotes(); }; menu.Items.Add(del);
                if (a.Subtype is Core.Pdfium.Native.AnnotText or Core.Pdfium.Native.AnnotFreeText or Core.Pdfium.Native.AnnotHighlight)
                { var ed = new MenuItem { Header = "Edit comment…" }; ed.Click += (_, _) => { var v = Ui.Prompt("Edit comment", "Comment", a.Contents, true); if (v != null) { AnnotationEditor.SetContents(Document, page, a.Index, v); LoadNotes(); } }; menu.Items.Add(ed); }
                item.ContextMenu = menu;
                Notes.Items.Add(item);
            }
        }));
    }

    private void UpdateRightPanel()
    {
        if (Tab.CopilotOpen)
        {
            if (RightContent.Content is not CopilotPanel) RightContent.Content = new CopilotPanel(this);
            RightColumn.Width = new GridLength(Math.Max(320, Math.Min(420, ActualWidth * 0.3)));
        }
        else if (_inspector != null)
        {
            RightContent.Content = _inspector;
            RightColumn.Width = new GridLength(280);
        }
        else { RightContent.Content = null; RightColumn.Width = new GridLength(0); }
        _copilotToggle!.IsChecked = Tab.CopilotOpen;
    }

    private void OnKeys(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if (e.OriginalSource is TextBox && !(ctrl && e.Key is Key.S or Key.P or Key.F)) return;
        if (ctrl && e.Key == Key.S) { _ = shift ? SaveAsAsync() : SaveAsync(); e.Handled = true; }
        else if (ctrl && e.Key == Key.P) { Print(); e.Handled = true; }
        else if (ctrl && e.Key == Key.F) { OpenSearch(); e.Handled = true; }
        else if (ctrl && e.Key == Key.Z) { Undo(); e.Handled = true; }
        else if (ctrl && (e.Key == Key.Y || shift && e.Key == Key.Z)) { Redo(); e.Handled = true; }
        else if (ctrl && e.Key is Key.OemPlus or Key.Add) { View.ZoomIn(); e.Handled = true; }
        else if (ctrl && e.Key is Key.OemMinus or Key.Subtract) { View.ZoomOut(); e.Handled = true; }
        else if (ctrl && e.Key is Key.D0 or Key.NumPad0) { View.FitWidth(); e.Handled = true; }
        else if (ctrl && e.Key is Key.D1 or Key.NumPad1) { View.ActualSize(); e.Handled = true; }
        else if (ctrl && alt && e.Key == Key.G) { SetGrid(Tab.Mode != DocumentMode.Pages); e.Handled = true; }
        else if (ctrl && alt && e.Key == Key.S) { Tab.SidebarOpen = !Tab.SidebarOpen; UpdateSidebar(); e.Handled = true; }
        else if (Tab.Mode == DocumentMode.Pages && ctrl && e.Key == Key.C) { CopyPages(); e.Handled = true; }
        else if (Tab.Mode == DocumentMode.Pages && ctrl && e.Key == Key.V) { PastePages(); e.Handled = true; }
        else if (Tab.Mode == DocumentMode.Pages && ctrl && e.Key == Key.X) { CopyPages(); DeletePages(); e.Handled = true; }
        else if (Tab.Mode == DocumentMode.Pages && e.Key == Key.Delete) { DeletePages(); e.Handled = true; }
        else if (ctrl && e.Key == Key.A && Tab.Mode == DocumentMode.Pages) { Grid.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Escape && Tab.Mode != DocumentMode.Read && _textEditor == null) { SetMode(DocumentMode.Read); e.Handled = true; }
    }

    private void Undo() { CommitTextEdit(); if (!Document.Undo.UndoLast()) SetStatus("Nothing to undo"); else SetStatus("Undo " + Document.Undo.RedoName); }
    private void Redo() { if (!Document.Undo.RedoLast()) SetStatus("Nothing to redo"); else SetStatus("Redo " + Document.Undo.UndoName); }

    // ------------------------------------------------------------------ IEditorHost

    public void OpenUri(string uri)
    {
        if (uri.StartsWith("#page=", StringComparison.Ordinal) && int.TryParse(uri[6..], out var p)) { View.ScrollToPage(p - 1); return; }
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto")) { SetStatus("Blocked link: " + uri); return; }
        if (Ui.Confirm("Open link?", $"This document links to:\n{uri}", "Open")) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
    }

    public void GoTo(int page, float? yPoints)
    {
        double? y = yPoints.HasValue ? Document.GetGeometry(page).ToDisplay(0, yPoints.Value).dy : null;
        View.ScrollToPage(page, y);
    }

    public void SetStatus(string text) => _main.ShowToast(text);
    public void OnSelectionChanged(string? selectedText) { _selectedText = selectedText; (RightContent.Content as CopilotPanel)?.SelectionChanged(selectedText); }
    private string? _selectedText;
    public string? SelectedText => _selectedText;
    public string? Prompt(string title, string label, string initial = "") => Ui.Prompt(title, label, initial, multiline: label.Contains("omment") || title.Contains("Text box"));

    private byte[]? _pendingStamp;
    public byte[]? PendingStamp => _pendingStamp;
    public void StampPlaced() { _pendingStamp = null; SetStatus("Placed. Drag it in Edit mode to move."); }

    private void Try(string what, Action a)
    {
        try { a(); }
        catch (Exception ex) { Ui.Message($"{what} failed", ex.Message); }
    }

    private void DrawHostOverlay(DrawingContext dc)
    {
        if (_searchHits.Count == 0) return;
        var hit = (Brush)FindResource("SearchHit");
        var cur = new SolidColorBrush(Color.FromArgb(140, 255, 149, 0));
        var vp = View.Viewport;
        for (int i = 0; i < _searchHits.Count; i++)
        {
            var h = _searchHits[i];
            var g = Document.GetGeometry(h.PageIndex);
            foreach (var r in h.Rects)
            {
                var (x, y, w, hh) = g.ToDisplay(r);
                var cr = View.ContentRect(h.PageIndex, new Rect(x - 1, y - 1, w + 2, hh + 2));
                if (cr.Bottom < vp.Y - 200 || cr.Top > vp.Bottom + 200) break;
                dc.DrawRoundedRectangle(i == _searchIndex ? cur : hit, null, cr, 2, 2);
            }
        }
    }
}
