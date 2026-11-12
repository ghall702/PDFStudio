using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PdfStudio.Core.AI;
using PdfStudio.Core.Services;
using PdfStudio.Dialogs;
using PdfStudio.Services;

namespace PdfStudio;

/// <summary>
/// Settings. Opens at a size that fits the monitor it appears on (work area, taskbar and DPI accounted for), restores
/// the last size when that still fits, scrolls every page, and switches to a compact single-column layout with a
/// category dropdown on narrow windows. Changes apply immediately.
/// </summary>
public sealed class SettingsWindow : Window
{
    private static readonly (string id, string title, string glyph)[] Categories =
    {
        ("general", "General", ""), ("appearance", "Appearance", ""), ("viewing", "PDF Viewing", ""), ("performance", "Performance", ""),
        ("editing", "Editing", ""), ("ocr", "OCR & Conversion", ""), ("compression", "Compression", ""), ("printing", "Printing", ""),
        ("ai", "AI & OpenAI", ""), ("presentation", "Presentation Generation", ""), ("finder", "Finder Integration", ""),
        ("shortcuts", "Keyboard Shortcuts", ""), ("privacy", "Privacy & Security", ""), ("about", "About & Updates", ""),
    };

    private readonly Grid _root = new();
    private readonly ListBox _nav = new();
    private readonly ComboBox _navCompact = new();
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, PanningMode = PanningMode.VerticalOnly };
    private readonly StackPanel _page = new() { Margin = new Thickness(28, 22, 28, 32), MaxWidth = 760 };
    private static AppSettings S => AppServices.Settings;

    public SettingsWindow(string? initial = null)
    {
        Title = "Settings — PDF Studio";
        Background = (Brush)Application.Current.FindResource("PanelBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        UseLayoutRounding = true;
        ShowInTaskbar = false;
        MinWidth = 420; MinHeight = 360;
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        _root.ColumnDefinitions.Add(new ColumnDefinition());
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition());
        var navBorder = new Border { Background = (Brush)Application.Current.FindResource("SidebarBg"), Padding = new Thickness(10, 14, 10, 10), Child = _nav };
        Grid.SetRowSpan(navBorder, 2);
        _root.Children.Add(navBorder);
        _nav.Background = Brushes.Transparent; _nav.BorderThickness = new Thickness(0);
        ScrollViewer.SetHorizontalScrollBarVisibility(_nav, ScrollBarVisibility.Disabled);
        foreach (var (id, title, glyph) in Categories)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 7, 4, 7) };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Width = 26, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource("TextSecondary") });
            sp.Children.Add(new TextBlock { Text = title, FontSize = 13.5, Foreground = (Brush)Application.Current.FindResource("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis });
            _nav.Items.Add(new ListBoxItem { Content = sp, Tag = id });
            _navCompact.Items.Add(new ComboBoxItem { Content = title, Tag = id });
        }
        _navCompact.Margin = new Thickness(16, 12, 16, 0);
        _navCompact.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_navCompact, 1);
        _root.Children.Add(_navCompact);
        _scroll.Content = _page;
        Grid.SetColumn(_scroll, 1); Grid.SetRow(_scroll, 1);
        _root.Children.Add(_scroll);
        Content = _root;
        _nav.SelectionChanged += (_, _) => { if (_nav.SelectedItem is ListBoxItem i) { _navCompact.SelectedIndex = _nav.SelectedIndex; Show((string)i.Tag); } };
        _navCompact.SelectionChanged += (_, _) => { if (_navCompact.SelectedIndex >= 0 && _nav.SelectedIndex != _navCompact.SelectedIndex) _nav.SelectedIndex = _navCompact.SelectedIndex; };
        SizeChanged += (_, e) => ApplyResponsive(e.NewSize.Width);
        SourceInitialized += (_, _) => { FitToMonitor(); WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark); };
        Closed += (_, _) => { S.SettingsWidth = ActualWidth; S.SettingsHeight = ActualHeight; S.Save(); };
        _nav.SelectedIndex = Math.Max(0, Array.FindIndex(Categories, c => c.id == initial));
    }

    // ------------------------------------------------------------------ sizing

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);

    /// <summary>Picks a size that fits the work area of the monitor the owner is on, and centres on it.</summary>
    private void FitToMonitor()
    {
        var src = Owner ?? Application.Current.MainWindow;
        var hwnd = src != null ? new WindowInteropHelper(src).Handle : new WindowInteropHelper(this).Handle;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        Rect work;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref mi))
            work = new Rect(mi.rcWork.Left / dpi, mi.rcWork.Top / dpi, (mi.rcWork.Right - mi.rcWork.Left) / dpi, (mi.rcWork.Bottom - mi.rcWork.Top) / dpi);
        else work = SystemParameters.WorkArea;
        double w = Math.Min(S.SettingsWidth ?? 920, work.Width - 24), h = Math.Min(S.SettingsHeight ?? 680, work.Height - 24);
        w = Math.Max(Math.Min(MinWidth, work.Width - 8), w); h = Math.Max(Math.Min(MinHeight, work.Height - 8), h);
        Width = w; Height = h;
        MaxWidth = work.Width; MaxHeight = work.Height;
        Left = work.Left + (work.Width - w) / 2; Top = work.Top + (work.Height - h) / 2;
    }

    private void ApplyResponsive(double width)
    {
        foreach (var a in _narrow) a(width < 560);
        bool compact = width < 680;
        _root.ColumnDefinitions[0].Width = new GridLength(compact ? 0 : 220);
        _navCompact.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        _page.Margin = compact ? new Thickness(16, 12, 16, 24) : new Thickness(28, 22, 28, 32);
    }

    // ------------------------------------------------------------------ building blocks

    private static Brush R(string key) => (Brush)Application.Current.FindResource(key);

    private void Header(string title, string? subtitle = null)
    {
        _page.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("H2") });
        if (subtitle != null) _page.Children.Add(new TextBlock { Text = subtitle, Foreground = R("TextSecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6), FontSize = 12.5 });
    }

    private void Group(string title) => _page.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 22, 0, 6) });

    private Border Card(UIElement child) { var b = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), Child = child }; _page.Children.Add(b); return b; }

    private void Toggle(string label, bool value, Action<bool> set, string? help = null)
    {
        var sp = new StackPanel();
        var cb = new CheckBox { Style = (Style)Application.Current.FindResource("Switch"), IsChecked = value, Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Foreground = R("TextPrimary") } };
        cb.Click += (_, _) => { set(cb.IsChecked == true); S.Save(); };
        sp.Children.Add(cb);
        if (help != null) sp.Children.Add(new TextBlock { Text = help, Foreground = R("TextSecondary"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 50, 0) });
        Card(sp);
    }

    private ComboBox Choice<T>(string label, IEnumerable<T> options, T value, Action<T> set, Func<T, string>? text = null, string? help = null)
    {
        var cb = new ComboBox { MinWidth = 200, MaxWidth = 360, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var o in options) cb.Items.Add(new ComboBoxItem { Content = text?.Invoke(o) ?? o?.ToString(), Tag = o });
        cb.SelectedIndex = options.ToList().FindIndex(o => Equals(o, value));
        cb.SelectionChanged += (_, _) => { if (cb.SelectedItem is ComboBoxItem i) { set((T)i.Tag!); S.Save(); } };
        Row(label, cb, help);
        return cb;
    }

    private TextBox TextRow(string label, string value, Action<string> set, string? help = null, double width = 260)
    {
        var tb = new TextBox { Text = value, Width = width, HorizontalAlignment = HorizontalAlignment.Right };
        tb.LostFocus += (_, _) => { set(tb.Text); S.Save(); };
        Row(label, tb, help);
        return tb;
    }

    private void Slider(string label, double min, double max, double value, Action<double> set, string format, string? help = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var s = new Slider { Minimum = min, Maximum = max, Value = value, Width = 180, VerticalAlignment = VerticalAlignment.Center };
        var t = new TextBlock { Text = string.Format(format, value), Width = 64, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextSecondary") };
        s.ValueChanged += (_, _) => { t.Text = string.Format(format, s.Value); set(s.Value); };
        s.LostMouseCapture += (_, _) => S.Save();
        sp.Children.Add(s); sp.Children.Add(t);
        Row(label, sp, help);
    }

    private void Row(string label, FrameworkElement control, string? help = null)
    {
        // Wide: label left, control right. Narrow: stacked (WrapPanel-like via Grid with star column).
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(new TextBlock { Text = label, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Foreground = R("TextPrimary") });
        if (help != null) left.Children.Add(new TextBlock { Text = help, Foreground = R("TextSecondary"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        g.Children.Add(left);
        Grid.SetColumn(control, 1);
        control.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(control);
        Card(g);
        // Very narrow windows: put the control under the label.
        _narrow.Add(narrow =>
        {
            Grid.SetColumn(control, narrow ? 0 : 1); Grid.SetRow(control, narrow ? 1 : 0);
            if (g.RowDefinitions.Count == 0) { g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); }
            control.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            control.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        });
        _narrow[^1](ActualWidth > 0 && ActualWidth < 560);
    }

    private readonly List<Action<bool>> _narrow = new();

    private Button Btn(string text, System.Action a, bool accent = false)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 6, 14, 6) };
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        b.Click += (_, _) => a();
        return b;
    }

    private WrapPanel Actions(params Button[] buttons) { var wp = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) }; foreach (var b in buttons) wp.Children.Add(b); _page.Children.Add(wp); return wp; }

    private void Note(string text) => _page.Children.Add(new TextBlock { Text = text, Foreground = R("TextSecondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 6) });

    // ------------------------------------------------------------------ pages

    private void Show(string id)
    {
        _page.Children.Clear();
        _narrow.Clear();
        _scroll.ScrollToTop();
        switch (id)
        {
            case "general":
                Header("General");
                Toggle("Reopen documents from last time", S.RestoreTabsOnStart, v => S.RestoreTabsOnStart = v);
                Toggle("Ask before closing a document with unsaved changes", S.ConfirmBeforeClosingUnsaved, v => S.ConfirmBeforeClosingUnsaved = v);
                Choice("Number of recent files", new[] { 10, 20, 30, 50, 100 }, S.RecentFilesLimit, v => S.RecentFilesLimit = v);
                Group("Default PDF app");
                Note(DefaultAppService.IsDefault() ? "PDF Studio is your default PDF app." : "PDF Studio isn't your default PDF app. Windows asks you to confirm the choice in Settings.");
                Actions(Btn("Make PDF Studio my default PDF app", DefaultAppService.OpenDefaultAppsSettings, true));
                break;
            case "appearance":
                Header("Appearance");
                Choice("Theme", Enum.GetValues<ThemeMode>(), S.Theme, v => { S.Theme = v; ThemeService.Apply(v); Show("appearance"); }, v => v == ThemeMode.System ? "Use Windows setting" : v.ToString());
                Toggle("Reduce motion", S.ReduceMotion, v => S.ReduceMotion = v, "Turns off animated scrolling and transitions.");
                Toggle("Show page shadows", S.ShowPageShadows, v => S.ShowPageShadows = v);
                break;
            case "viewing":
                Header("PDF Viewing");
                Choice("Page layout", Enum.GetValues<DefaultViewMode>(), S.ViewMode, v => S.ViewMode = v, v => v switch { DefaultViewMode.SinglePage => "Single page", DefaultViewMode.TwoPage => "Two pages", DefaultViewMode.TwoPageContinuous => "Two pages, continuous", _ => "Continuous scroll" });
                Choice("Zoom when opening", Enum.GetValues<DefaultZoom>(), S.Zoom, v => S.Zoom = v, v => v switch { DefaultZoom.FitPage => "Fit page", DefaultZoom.ActualSize => "Actual size", DefaultZoom.Remember => "Remember per document", _ => "Fit width" });
                Toggle("Smooth scrolling", S.SmoothScrolling, v => S.SmoothScrolling = v, "Mouse-wheel steps glide; touchpads always scroll 1:1 with your fingers.");
                Slider("Wheel animation", 0, 250, S.WheelAnimationMs, v => S.WheelAnimationMs = (int)v, "{0:0} ms");
                Slider("Scroll speed", 0.5, 2.5, S.WheelScrollMultiplier, v => S.WheelScrollMultiplier = v, "{0:0.0}×");
                Toggle("Show cover page on its own in two-page view", S.TwoPageCoverAlone, v => S.TwoPageCoverAlone = v);
                Toggle("Highlight form fields", S.HighlightFormFields, v => S.HighlightFormFields = v);
                Note("Viewing changes apply to documents opened from now on.");
                break;
            case "performance":
                Header("Performance", "PDF Studio renders only what you can see (plus a little ahead) and uses spare memory as a cache, giving it back when Windows needs it.");
                Choice("Memory for page caching", new[] { 0.5, 1.0, 1.5, 2.0 }, S.CacheScale, v => { S.CacheScale = v; Core.Rendering.MemoryBudget.UserScale = v; },
                    v => v switch { 0.5 => "Conservative", 1.5 => "Generous", 2.0 => "Maximum", _ => "Automatic (recommended)" },
                    $"Page cache now: up to {Core.Rendering.MemoryBudget.PageCacheBytes / 1048576} MB (of {Core.Rendering.MemoryBudget.TotalPhysicalBytes / (1L << 30)} GB RAM).");
                Choice("Background tasks at once", new[] { 1, 2, 3, 4 }, S.BackgroundConcurrency, v => S.BackgroundConcurrency = v, help: "OCR, compression and conversions always run below the viewer's priority.");
                Toggle("Show performance overlay (fps, frame times, cache)", S.ShowPerformanceOverlay, v => S.ShowPerformanceOverlay = v);
                Group("Now");
                var hub = AppServices.Hub;
                Note($"Page cache: {hub.Pages.Bytes / 1048576} MB in {hub.Pages.Count} bitmaps · thumbnails: {hub.Thumbnails.Bytes / 1048576} MB · process: {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB");
                Actions(Btn("Free memory now", () => { hub.Pages.Clear(); hub.Thumbnails.Clear(); GC.Collect(); Show("performance"); }));
                break;
            case "editing":
                Header("Editing");
                TextRow("Author name (for comments)", S.AuthorName, v => { S.AuthorName = v; Core.Editing.AnnotationEditor.DefaultAuthor = v; });
                TextRow("Default font for new text", S.DefaultFont, v => S.DefaultFont = v, width: 200);
                Choice("Default font size", new[] { 9.0, 10, 11, 12, 14, 16, 18, 24 }, S.DefaultFontSize, v => S.DefaultFontSize = v, v => v + " pt");
                Toggle("Keep the original font when editing text", S.KeepOriginalFontWhenPossible, v => S.KeepOriginalFontWhenPossible = v, "Missing characters are drawn with a matching installed font; you'll be told when that happens.");
                break;
            case "ocr":
                Header("OCR & Conversion", "Standard OCR runs entirely offline.");
                var engines = Core.Ocr.OcrEngines.Available.Select(e => e.Name).ToList();
                _ = AppServices.Ocr;
                engines = Core.Ocr.OcrEngines.Available.Select(e => e.Name).ToList();
                Choice("OCR engine", engines.Prepend("Automatic"), S.OcrEngine ?? "Automatic", v => S.OcrEngine = v == "Automatic" ? null : v);
                var langs = AppServices.Ocr?.Languages ?? Array.Empty<string>();
                if (langs.Count > 0) Choice("Default OCR language", langs, langs.FirstOrDefault(l => l.Equals(S.OcrLanguage, StringComparison.OrdinalIgnoreCase)) ?? langs[0], v => S.OcrLanguage = v);
                else Note("No OCR languages found. Add a language with “Optical character recognition” in Windows Settings ▸ Time & language ▸ Language & region, or install Tesseract OCR.");
                Toggle("Straighten skewed scans", S.OcrDeskew, v => S.OcrDeskew = v);
                Choice("OCR resolution", new[] { 200, 300, 400 }, S.OcrDpi, v => S.OcrDpi = v, v => $"{v} dpi");
                TextRow("Tesseract executable (optional)", S.TesseractPath ?? "", v => { S.TesseractPath = string.IsNullOrWhiteSpace(v) ? null : v; Core.Ocr.TesseractEngine.ConfiguredPath = S.TesseractPath; });
                Toggle("Word export: preserve layout by default", S.WordPreserveLayoutDefault, v => S.WordPreserveLayoutDefault = v);
                Group("PDF/A and HTML");
                TextRow("veraPDF validator (optional)", S.VeraPdfPath ?? "", v => S.VeraPdfPath = string.IsNullOrWhiteSpace(v) ? null : v);
                Note($"veraPDF: {(S.VeraPdfPath ?? Core.Tools.PdfAValidator.FindVeraPdf() ?? "not found — PDF/A results are checked by PDF Studio but not certified")}. HTML to PDF browser: {(Core.Conversion.HtmlToPdf.FindBrowser() ?? "not found")}.");
                Group("Office conversion");
                Note($"Microsoft Office: {(Type.GetTypeFromProgID("Word.Application") != null ? "found" : "not found")} · LibreOffice: {(Core.Conversion.PdfConverter.FindLibreOffice() ?? "not found")}");
                break;
            case "compression":
                Header("Compression");
                Choice("Default level", new[] { "Extreme", "Recommended", "Low" }, S.CompressionDefault, v => S.CompressionDefault = v);
                Toggle("Remove metadata when compressing", S.CompressionRemoveMetadata, v => S.CompressionRemoveMetadata = v);
                TextRow("Suffix for compressed files", S.CompressedSuffix, v => S.CompressedSuffix = v, width: 160);
                Note("Compression always writes a new file and never overwrites the original.");
                break;
            case "printing":
                Header("Printing");
                Toggle("Print comments and markup", S.PrintAnnotations, v => S.PrintAnnotations = v);
                Toggle("Fall back to printing as image when a page fails", S.PrintAsImageFallback, v => S.PrintAsImageFallback = v);
                Choice("Print-as-image resolution", new[] { 150, 300, 600 }, S.PrintImageDpi, v => S.PrintImageDpi = v, v => $"{v} dpi");
                break;
            case "ai": BuildAi(); break;
            case "presentation":
                Header("Presentation Generation");
                Choice("Default design", Core.Presentation.TemplateLibrary.All, Core.Presentation.TemplateLibrary.Get(S.DefaultTemplate), v => S.DefaultTemplate = v.Id, v => $"{v.Name} ({v.Category})");
                Choice("Slide format", new[] { "16:9", "4:3" }, S.DefaultSlideFormat, v => S.DefaultSlideFormat = v);
                Choice("Text density", new[] { "Minimal", "Balanced", "Detailed" }, S.DefaultTextDensity, v => S.DefaultTextDensity = v);
                Choice("Speaker notes", new[] { "None", "Brief", "Detailed", "Full script" }, S.DefaultSpeakerNotes, v => S.DefaultSpeakerNotes = v);
                Choice("Generated image style", new[] { "Flat illustration", "Photorealistic", "Watercolour", "Flat vector", "Educational diagram", "Minimalist", "Cartoon", "Professional photography" }, S.ImageStyle, v => S.ImageStyle = v);
                break;
            case "finder": BuildFinder(); break;
            case "shortcuts":
                Header("Keyboard Shortcuts");
                foreach (var (k, d) in new[] { ("Ctrl+O", "Open"), ("Ctrl+T", "i ♡ tools"), ("Ctrl+S", "Save"), ("Ctrl+Shift+S", "Save As"), ("Ctrl+P", "Print"), ("Ctrl+F", "Find"), ("Ctrl+Z", "Undo"), ("Ctrl+Y", "Redo"),
                    ("Ctrl+C / Ctrl+V / Ctrl+X", "Copy / paste / cut (text, images, pages)"), ("Ctrl+A", "Select all pages (page grid)"), ("Ctrl+ + / Ctrl+ −", "Zoom in / out"), ("Ctrl+0", "Fit width"), ("Ctrl+1", "Actual size"),
                    ("Ctrl+mouse wheel / pinch", "Zoom at the pointer"), ("Ctrl+Tab", "Next tab"), ("Ctrl+W", "Close tab"), ("Delete", "Delete selection"), ("F11", "Full screen"),
                    ("Ctrl+Alt+G", "Page thumbnails"), ("Ctrl+Alt+S", "Sidebar"), ("Space / Shift+Space", "Page down / up"), ("Middle-drag or Space+drag", "Pan"), ("Ctrl+,", "Settings") })
                {
                    var g = new DockPanel();
                    var key = new Border { Background = R("ContentBg"), CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 2, 8, 2), Child = new TextBlock { Text = k, FontFamily = new FontFamily("Consolas"), Foreground = R("TextPrimary") } };
                    DockPanel.SetDock(key, Dock.Right);
                    g.Children.Add(key);
                    g.Children.Add(new TextBlock { Text = d, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                    Card(g);
                }
                break;
            case "privacy":
                Header("Privacy & Security", "Documents stay on this PC. Nothing is uploaded unless you start an AI action and confirm it.");
                Toggle("Confirm before sending document content to OpenAI", S.ConfirmBeforeUpload, v => S.ConfirmBeforeUpload = v);
                Toggle("Keep crash-recovery copies of edited documents", S.CrashRecovery, v => S.CrashRecovery = v, "Stored in your local app data folder and deleted after you save or close.");
                Toggle("Warn before invalidating digital signatures", S.WarnBeforeInvalidatingSignatures, v => S.WarnBeforeInvalidatingSignatures = v);
                Toggle("Clear recent files when closing PDF Studio", S.ClearRecentsOnExit, v => S.ClearRecentsOnExit = v);
                Actions(Btn("Clear recent files", () => AppServices.Recents.ClearRecents()), Btn("Clear Ask Copilot history", () => { foreach (var d in MainWindow.Instance?.Documents ?? Enumerable.Empty<ViewModels.DocumentTab>()) d.Chat.Clear(); }),
                        Btn("Delete all local data…", () =>
                        {
                            if (!Ui.Confirm("Delete all local data?", "Removes the saved OpenAI key, signatures, thumbnails, recovery copies and logs from this PC. Your PDFs are not touched.", "Delete")) return;
                            AppServices.Secrets.Delete(AppServices.OpenAiKeyName);
                            foreach (var sub in new[] { "Thumbs", "Recovery", "Logs", "Signatures", "secrets" })
                                try { Directory.Delete(System.IO.Path.Combine(AppSettings.LocalDataFolder, sub), true); } catch { }
                            try { Directory.Delete(System.IO.Path.Combine(AppSettings.AppDataFolder, "Signatures"), true); } catch { }
                            AppServices.Recents.ClearRecents();
                            Ui.Info("Local data deleted", "Done.");
                        }));
                break;
            case "about":
                Header("About PDF Studio");
                Note($"PDF Studio for Windows {typeof(SettingsWindow).Assembly.GetName().Version}\n.NET {Environment.Version} · {RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}");
                Note("Uses PDFium (BSD-3-Clause), SkiaSharp (MIT), Open XML SDK (MIT), PDFsharp (MIT), and the Finder for Windows / DownloadDock integration libraries. Full notices: THIRD-PARTY-NOTICES.md in the install folder.");
                Actions(Btn("Open third-party notices", () => OpenFile(System.IO.Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md"))),
                        Btn("Open log & data folder", () => Process.Start(new ProcessStartInfo(AppSettings.LocalDataFolder) { UseShellExecute = true })));
                Toggle("Check for updates on GitHub", S.CheckForUpdates, v => S.CheckForUpdates = v, "Once a day PDF Studio asks GitHub for the latest release number. Nothing else is sent.");
                Actions(Btn("Open releases page", () => OpenFile(UpdateCheck.ReleasesPage)));
                break;
        }
    }

    private static void OpenFile(string p) { try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch { } }

    private void BuildFinder()
    {
        Header("Finder Integration", "Use Finder for Windows for Open, Save As and folder choices, “Show in Finder”, and export notifications.");
        var f = AppServices.Finder;
        Toggle("Use Finder for Windows", S.UseFinder, v => { S.UseFinder = v; if (v) f.Start(); else _ = f.StopAsync(); Show("finder"); }, "When off, the standard Windows dialogs and File Explorer are used.");
        if (!S.UseFinder) return;
        Note($"Finder installed: {(f.IsInstalled ? "yes" : "no — the Windows dialogs will be used automatically")} · connected: {(f.Connected ? "yes" : "no")}");
        Toggle("Start Finder if it isn't running (when Finder allows it)", S.StartFinderIfNeeded, v => S.StartFinderIfNeeded = v);
        Toggle("Tell Finder about exported files", S.NotifyFinderAfterExport, v => S.NotifyFinderAfterExport = v, "Finder refreshes and highlights them; it never steals focus.");
        Toggle("Tag files PDF Studio exports", S.ApplyFinderTags, v => { S.ApplyFinderTags = v; Show("finder"); }, "Adds a Finder colour tag to every exported or converted file.");
        if (S.ApplyFinderTags) Choice("Tag", new[] { "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Grey" }, S.ExportTag, v => S.ExportTag = v);
        Actions(Btn("Test: choose a file with Finder", async () =>
        {
            var r = await AppServices.Dialogs.OpenAsync(this, "Test", false, FileFilter.Pdf, FileFilter.All);
            Ui.Info("Finder test", (r.Length > 0 ? r[0] : "Cancelled") + $"\nShown by: {AppServices.Dialogs.LastSource}");
        }));
    }

    private void BuildAi()
    {
        Header("AI & OpenAI", "Ask Copilot uses your own OpenAI API key. API usage is billed by OpenAI separately from any ChatGPT subscription.");
        Toggle("Enable AI features", S.AiEnabled, v => { S.AiEnabled = v; if (!v) AppServices.ReleaseAi(); Show("ai"); });
        if (!S.AiEnabled) { Note("When off, nothing AI-related is loaded and no network connections are made."); return; }

        Group("API key");
        var key = new PasswordBox { Width = 320 };
        var shown = new TextBox { Width = 320, Visibility = Visibility.Collapsed };
        var has = AppServices.HasApiKey;
        var keyPanel = new StackPanel();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(key); row.Children.Add(shown);
        var show = new CheckBox { Content = "Show", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        show.Click += (_, _) => { if (show.IsChecked == true) { shown.Text = key.Password.Length > 0 ? key.Password : AppServices.Secrets.Get(AppServices.OpenAiKeyName) ?? ""; shown.Visibility = Visibility.Visible; key.Visibility = Visibility.Collapsed; } else { key.Password = shown.Text; shown.Visibility = Visibility.Collapsed; key.Visibility = Visibility.Visible; } };
        row.Children.Add(show);
        keyPanel.Children.Add(new TextBlock { Text = has ? "A key is saved (encrypted for your Windows account with DPAPI). Enter a new one to replace it." : "Paste your key (starts with sk-). It's encrypted for your Windows account and never written to logs.", TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8) });
        keyPanel.Children.Add(row);
        Card(keyPanel);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(2, 4, 0, 4) };
        string Entered() => shown.Visibility == Visibility.Visible ? shown.Text.Trim() : key.Password.Trim();
        Actions(
            Btn("Save key", () => { if (Entered().Length > 10) { AppServices.Secrets.Set(AppServices.OpenAiKeyName, Entered()); AppServices.ReleaseAi(); status.Text = "Key saved."; key.Password = ""; shown.Text = ""; } }, true),
            Btn("Test connection", async () =>
            {
                if (Entered().Length > 10) { AppServices.Secrets.Set(AppServices.OpenAiKeyName, Entered()); AppServices.ReleaseAi(); }
                status.Text = "Testing…";
                try { var n = await AppServices.Ai.TestAsync(); status.Text = $"Connected. Your account can see {n} models."; await AppServices.RefreshModelsAsync(); Show("ai"); }
                catch (AiException ex) { status.Text = ex.Friendly; }
            }),
            Btn("Remove key", () => { AppServices.Secrets.Delete(AppServices.OpenAiKeyName); AppServices.ReleaseAi(); Show("ai"); }));
        _page.Children.Add(status);

        Group("Models");
        if (AppServices.Models.Count == 0) Note("Refresh to load the models your account can use. Retired and legacy models (GPT-4, GPT-4o, o-series, GPT-5/5.1) and audio/embedding models are excluded automatically.");
        Actions(Btn("Refresh models", async () => { try { await AppServices.RefreshModelsAsync(); Show("ai"); } catch (AiException ex) { status.Text = ex.Friendly; } }));
        if (AppServices.Models.Count > 0)
        {
            var models = AppServices.Models;
            Choice("Default model (answers, summaries, presentations)", models.Select(m => m.Id), S.DefaultModel ?? models[0].Id, v => S.DefaultModel = v, id => ModelCatalog.Find(models, id)?.Display ?? id);
            Choice("Fast model (quick actions)", models.Select(m => m.Id), S.FastModel ?? models[0].Id, v => S.FastModel = v, id => ModelCatalog.Find(models, id)?.Display ?? id);
            Choice("Vision model (AI transcription)", models.Where(m => m.Vision).Select(m => m.Id), S.VisionModel ?? S.DefaultModel ?? models[0].Id, v => S.VisionModel = v, id => ModelCatalog.Find(models, id)?.Display ?? id);
            var efforts = ModelCatalog.Find(models, S.DefaultModel)?.ReasoningEfforts ?? Array.Empty<string>();
            if (efforts.Count > 0) Choice("Reasoning effort", efforts, efforts.Contains(S.ReasoningEffort) ? S.ReasoningEffort : efforts[0], v => S.ReasoningEffort = v, help: "Only the levels the selected model supports are shown.");
            if (AppServices.ImageModels.Count > 0) Choice("Image model (presentations)", AppServices.ImageModels, S.ImageModel ?? AppServices.ImageModels[0], v => S.ImageModel = v);
            Choice("Image quality", new[] { "low", "medium", "high" }, S.ImageQuality, v => S.ImageQuality = v, help: "Generated images are optional and cost extra.");
        }

        Group("Preferences");
        Choice("Default transcription method", Enum.GetValues<TranscriptionMethod>(), S.DefaultTranscription, v => S.DefaultTranscription = v, v => v == TranscriptionMethod.Ai ? "AI (online)" : "OCR (offline)");
        TextRow("Translate into", S.TranslationTargetLanguage, v => S.TranslationTargetLanguage = v);
        Choice("Confirm before requests estimated above", new double?[] { 0.05, 0.25, 1, 5, null }, S.ConfirmAboveUsd, v => S.ConfirmAboveUsd = v, v => v.HasValue ? $"${v:0.00}" : "Always confirm");
        Choice("Monthly spending warning", new double?[] { 5, 10, 25, 50, 100, null }, S.MonthlySpendWarningUsd, v => S.MonthlySpendWarningUsd = v, v => v.HasValue ? $"${v:0}" : "Off");

        Group("Usage (estimates)");
        var l = AppServices.Ledger;
        var se = l.Session; var mo = l.ThisMonth;
        Note($"This session: {se.input:N0} input + {se.output:N0} output tokens ≈ ${se.usd:0.00}\nThis month: {mo.input:N0} input + {mo.output:N0} output tokens ≈ ${mo.usd:0.00}\nToken counts come from OpenAI's responses; costs are estimates from the editable price table (model-policy.json). Check your OpenAI dashboard for billing.");
        Actions(Btn("Clear usage history", () => { l.Clear(); Show("ai"); }),
                Btn("Edit model policy & prices", () => { var p = System.IO.Path.Combine(AppSettings.AppDataFolder, "model-policy.json"); if (!File.Exists(p)) File.WriteAllText(p, System.Text.Json.JsonSerializer.Serialize(ModelCatalog.Policy, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); OpenFile(p); }));
    }
}
