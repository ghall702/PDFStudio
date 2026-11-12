using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PdfStudio.Core.Workflows;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;

namespace PdfStudio.Views;

/// <summary>The i ♡ tools tab.</summary>
public sealed class ToolsTab : TabViewModel
{
    public override string Title => "i ♡ tools";
    public override string? ToolTip => "Every PDF tool in one place";
}

/// <summary>Shared visuals for tool icons (used by the dashboard, tool windows and the workflow builder).</summary>
public static class Dashboard
{
    /// <summary>An original icon tile: rounded square in the category colour with a soft gradient, a Fluent glyph and an optional format badge.</summary>
    public static FrameworkElement ToolIcon(SuiteTool t, double size) => Icon(t.Glyph, t.Accent, t.Badge, size, t.Ai);

    public static FrameworkElement Icon(string glyph, Color accent, string? badge, double size, bool ai = false)
    {
        var light = Color.FromArgb(255, (byte)Math.Min(255, accent.R + 40), (byte)Math.Min(255, accent.G + 40), (byte)Math.Min(255, accent.B + 40));
        var tile = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.26),
            Background = new LinearGradientBrush(light, accent, 45),
            Child = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = size * 0.46, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var g = new Grid { Width = size + (badge != null || ai ? size * 0.18 : 0), Height = size + (badge != null || ai ? size * 0.12 : 0), VerticalAlignment = VerticalAlignment.Top };
        tile.HorizontalAlignment = HorizontalAlignment.Left; tile.VerticalAlignment = VerticalAlignment.Top;
        g.Children.Add(tile);
        if (badge != null)
        {
            g.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(4), Background = Brushes.White,
                BorderBrush = new SolidColorBrush(accent), BorderThickness = new Thickness(1), Padding = new Thickness(3, 0, 3, 0),
                Child = new TextBlock { Text = badge, FontSize = Math.Max(7.5, size * 0.2), FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(accent) },
            });
        }
        else if (ai)
        {
            g.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = size * 0.32, Foreground = new SolidColorBrush(Color.FromRgb(196, 160, 255)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        }
        return g;
    }
}

/// <summary>
/// The i ♡ tools dashboard: search, category filters, suggestions for the open document, favourites, recents and every
/// tool as a card. Cards accept files dropped from Finder/Explorer (dropping five PDFs on Merge opens Merge with them).
/// Purely a view over <see cref="ToolSuite"/>; nothing is loaded until a tool is launched.
/// </summary>
public sealed class ToolsDashboard : UserControl
{
    private readonly MainWindow _main;
    private readonly StackPanel _page = new() { MaxWidth = 1240, Margin = new Thickness(32, 26, 32, 40) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, PanningMode = PanningMode.VerticalOnly, CanContentScroll = false };
    private readonly TextBox _search = new();
    private readonly WrapPanel _pills = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 6) };
    private readonly StackPanel _content = new();
    private readonly StackPanel _suggestions = new();
    private SuiteCategory? _filter; // null = All
    private bool _workflowsOnly;
    private double _cardWidth = 300;
    private CancellationTokenSource? _recCts;
    private DocumentTab? _recFor;
    private readonly WorkflowStore _workflows = new();

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    public ToolsDashboard(MainWindow main)
    {
        _main = main;
        Background = R("ContentBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        Focusable = true;

        // Heading
        var heading = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, FontSize = 40, FontWeight = FontWeights.Bold, Foreground = R("TextPrimary") };
        heading.Inlines.Add(new System.Windows.Documents.Run("i "));
        heading.Inlines.Add(new System.Windows.Documents.Run("♥") { Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x38, 0x3B)) });
        heading.Inlines.Add(new System.Windows.Documents.Run(" tools"));
        System.Windows.Automation.AutomationProperties.SetName(heading, "i love tools");
        _page.Children.Add(heading);
        _page.Children.Add(new TextBlock
        {
            Text = "Every PDF tool in one place — merge, split, compress, convert, edit, protect and more. Everything runs on this PC unless you choose an AI tool.",
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 720, FontSize = 14.5,
            Foreground = R("TextSecondary"), Margin = new Thickness(0, 6, 0, 18),
        });

        // Search
        var searchBox = new Border { CornerRadius = new CornerRadius(20), Background = R("InputBg"), BorderBrush = R("InputBorder"), BorderThickness = new Thickness(1), Padding = new Thickness(14, 2, 14, 2), MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Stretch };
        var sg = new Grid();
        sg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sg.ColumnDefinitions.Add(new ColumnDefinition());
        sg.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Foreground = R("TextSecondary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        _search.BorderThickness = new Thickness(0); _search.Background = Brushes.Transparent; _search.FontSize = 14.5; _search.Padding = new Thickness(0, 8, 0, 8);
        System.Windows.Automation.AutomationProperties.SetName(_search, "Search tools");
        var placeholder = new TextBlock { Text = "Search tools — “compress”, “word”, “images”…", Foreground = R("TextTertiary"), FontSize = 14.5, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        _search.TextChanged += (_, _) => { placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Render(); };
        Grid.SetColumn(_search, 1); Grid.SetColumn(placeholder, 1);
        sg.Children.Add(placeholder); sg.Children.Add(_search);
        searchBox.Child = sg;
        _page.Children.Add(searchBox);

        // Category pills
        AddPill("All Tools", null, false, true);
        AddPill("Workflows", null, true);
        foreach (var c in new[] { SuiteCategory.Organise, SuiteCategory.Optimise, SuiteCategory.Convert, SuiteCategory.Edit, SuiteCategory.Security, SuiteCategory.Intelligence })
            AddPill(ToolSuite.CategoryName(c), c, false);
        _page.Children.Add(_pills);
        _page.Children.Add(_suggestions);
        _page.Children.Add(_content);
        _scroll.Content = _page;
        Content = _scroll;

        SizeChanged += (_, _) => { if (UpdateCardWidth()) Render(); };
        _scroll.SizeChanged += (_, _) => { if (UpdateCardWidth()) Render(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) { _workflows.Load(); Render(); RefreshSuggestions(); } };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control || e.Key == Key.OemQuestion) { _search.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape && _search.Text.Length > 0) { _search.Clear(); e.Handled = true; }
        };
        _search.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            var first = ToolSuite.Search(_search.Text).FirstOrDefault();
            if (first != null) await LaunchAsync(first, Array.Empty<string>());
        };
        UpdateCardWidth();
        Render();
    }

    public void Refresh() { _workflows.Load(); Render(); RefreshSuggestions(); }

    /// <summary>For the UI self-test: scroll extent vs viewport width, and the number of cards shown.</summary>
    public (double rightmost, double viewport, int cards) Measurements()
    {
        var cards = _content.Children.OfType<WrapPanel>().SelectMany(p => p.Children.OfType<FrameworkElement>()).ToList();
        double right = 0;
        foreach (var c in cards.Where(c => c.IsVisible))
            right = Math.Max(right, c.TransformToAncestor(_scroll).TransformBounds(new Rect(0, 0, c.ActualWidth, c.ActualHeight)).Right);
        foreach (var e in new FrameworkElement[] { _search, _pills })
            right = Math.Max(right, e.TransformToAncestor(_scroll).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight)).Right);
        return (right, _scroll.ViewportWidth, cards.Count);
    }

    public static ToolsDashboard? Find(MainWindow w) => FindChild(w);

    private static ToolsDashboard? FindChild(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is ToolsDashboard t && t.IsVisible) return t;
            if (FindChild(c) is { } found) return found;
        }
        return null;
    }

    private void AddPill(string text, SuiteCategory? cat, bool workflows, bool isChecked = false)
    {
        var rb = new RadioButton { GroupName = "suite-cat", IsChecked = isChecked, Margin = new Thickness(0, 0, 8, 8), Cursor = Cursors.Hand, Content = text, FontSize = 13.5 };
        rb.Template = PillTemplate();
        rb.Checked += (_, _) => { _filter = cat; _workflowsOnly = workflows; Render(); };
        _pills.Children.Add(rb);
    }

    private static ControlTemplate PillTemplate() => (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='RadioButton'>" +
        "<Border x:Name='B' CornerRadius='18' Padding='16,7' Background='{DynamicResource CardBg}' BorderBrush='{DynamicResource Separator}' BorderThickness='1'>" +
        "<ContentPresenter x:Name='C' TextElement.Foreground='{DynamicResource TextPrimary}' HorizontalAlignment='Center'/></Border>" +
        "<ControlTemplate.Triggers>" +
        "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource CardHover}'/></Trigger>" +
        "<Trigger Property='IsChecked' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource TextPrimary}'/><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource TextPrimary}'/><Setter TargetName='C' Property='TextElement.Foreground' Value='{DynamicResource ContentBg}'/></Trigger>" +
        "<Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger>" +
        "</ControlTemplate.Triggers></ControlTemplate>");

    private bool UpdateCardWidth()
    {
        // Each card carries a 16 px right margin, so a row of n cards needs n × (width + 16).
        double outer = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : ActualWidth;
        double avail = Math.Min(1240, Math.Max(240, outer - 64));
        int cols = Math.Max(1, (int)(avail / (300 + 16)));
        double w = Math.Floor(avail / cols) - 16 - 0.5;
        if (Math.Abs(w - _cardWidth) < 1) return false;
        _cardWidth = w;
        return true;
    }

    private ToolLaunch Launch(IReadOnlyList<string> files) => new(_main, files, _main.LastDocument);

    private async Task LaunchAsync(SuiteTool t, IReadOnlyList<string> files)
    {
        await ToolSuite.LaunchAsync(t, Launch(files));
        if (IsVisible) Render(); // recents changed
    }

    // ------------------------------------------------------------------ rendering

    private void Render()
    {
        _content.Children.Clear();
        var q = _search.Text.Trim();
        if (q.Length > 0)
        {
            var hits = ToolSuite.Search(q).Where(t => _filter == null || t.Category == _filter).ToList();
            _content.Children.Add(SectionTitle(hits.Count == 0 ? $"No tools match “{q}”" : $"{hits.Count} tool{(hits.Count == 1 ? "" : "s")} for “{q}”"));
            _content.Children.Add(Cards(hits));
            var wfHits = _workflows.All.Where(w => w.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || w.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            if (wfHits.Count > 0) { _content.Children.Add(SectionTitle("Workflows")); _content.Children.Add(WorkflowCards(wfHits, false)); }
            _suggestions.Visibility = Visibility.Collapsed;
            return;
        }
        _suggestions.Visibility = Visibility.Visible;
        if (_workflowsOnly)
        {
            _content.Children.Add(WorkflowCards(_workflows.All.ToList(), true));
            return;
        }
        if (_filter is { } f)
        {
            _content.Children.Add(Cards(ToolSuite.All.Where(t => t.Category == f).ToList()));
            return;
        }
        var favs = AppServices.Settings.FavouriteSuiteTools.Select(ToolSuite.Find).OfType<SuiteTool>().ToList();
        if (favs.Count > 0) { _content.Children.Add(SectionTitle("Favourites", "Click ☆ on any tool to pin it here.")); _content.Children.Add(Cards(favs, compact: true)); }
        var recent = ToolSuite.Recent.Where(t => !favs.Contains(t)).Take(6).ToList();
        if (recent.Count > 0) { _content.Children.Add(SectionTitle("Recently used")); _content.Children.Add(Cards(recent, compact: true)); }
        foreach (var cat in new[] { SuiteCategory.Organise, SuiteCategory.Optimise, SuiteCategory.Convert, SuiteCategory.Edit, SuiteCategory.Security, SuiteCategory.Intelligence })
        {
            _content.Children.Add(SectionTitle(ToolSuite.CategoryName(cat)));
            _content.Children.Add(Cards(ToolSuite.All.Where(t => t.Category == cat).ToList()));
        }
        _content.Children.Add(SectionTitle("Workflows", "Chain tools into reusable steps."));
        _content.Children.Add(WorkflowCards(_workflows.All.Take(3).ToList(), true));
    }

    private FrameworkElement SectionTitle(string text, string? sub = null)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 26, 0, 12) };
        sp.Children.Add(new TextBlock { Text = text, FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
        if (sub != null) sp.Children.Add(new TextBlock { Text = sub, FontSize = 12.5, Foreground = R("TextSecondary"), Margin = new Thickness(0, 2, 0, 0) });
        return sp;
    }

    private WrapPanel Cards(IReadOnlyList<SuiteTool> tools, bool compact = false)
    {
        var wp = new WrapPanel();
        foreach (var t in tools) wp.Children.Add(Card(t, compact));
        return wp;
    }

    private FrameworkElement Card(SuiteTool t, bool compact)
    {
        var card = new Border
        {
            Width = compact ? Math.Min(_cardWidth, 240) : _cardWidth, Margin = new Thickness(0, 0, 16, 16), Padding = compact ? new Thickness(14, 12, 14, 12) : new Thickness(18, 16, 18, 16),
            CornerRadius = new CornerRadius(14), Background = R("CardBg"), BorderBrush = R("Separator"), BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
            AllowDrop = true, Focusable = true, RenderTransform = new TranslateTransform(), ToolTip = compact ? t.Description : null,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, t.Title);
        var dp = new DockPanel();
        var head = new DockPanel();
        var icon = Dashboard.ToolIcon(t, compact ? 32 : 40);
        icon.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var star = new ToggleButton
        {
            Content = ToolSuite.IsFavourite(t.Id) ? "" : "", IsChecked = ToolSuite.IsFavourite(t.Id), FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = ToolSuite.IsFavourite(t.Id) ? new SolidColorBrush(Color.FromRgb(255, 184, 0)) : R("TextTertiary"),
            VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(4), ToolTip = "Favourite", Cursor = Cursors.Hand, Focusable = false,
            Opacity = ToolSuite.IsFavourite(t.Id) ? 1 : 0,
        };
        star.Click += (_, e) => { e.Handled = true; ToolSuite.ToggleFavourite(t.Id); Render(); };
        DockPanel.SetDock(star, Dock.Right);
        head.Children.Add(star);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = t.Title, FontSize = compact ? 14 : 16, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis });
        if (t.Ai) title.Children.Add(new TextBlock { Text = "AI · your OpenAI key", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(124, 77, 255)) });
        head.Children.Add(title);
        DockPanel.SetDock(head, Dock.Top);
        dp.Children.Add(head);
        if (!compact)
            dp.Children.Add(new TextBlock { Text = t.Description, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 18, Foreground = R("TextSecondary"), Margin = new Thickness(0, 10, 0, 0), MaxHeight = 56, TextTrimming = TextTrimming.WordEllipsis });
        card.Child = dp;

        void Hover(bool on)
        {
            card.BorderBrush = on ? new SolidColorBrush(t.Accent) : R("Separator");
            card.Background = on ? R("CardHover") : R("CardBg");
            if (!ToolSuite.IsFavourite(t.Id)) star.Opacity = on ? 1 : 0;
            ((TranslateTransform)card.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(on ? -2 : 0, TimeSpan.FromMilliseconds(120)) { EasingFunction = new QuadraticEase() });
        }
        card.MouseEnter += (_, _) => Hover(true);
        card.MouseLeave += (_, _) => Hover(false);
        card.GotKeyboardFocus += (_, _) => Hover(true);
        card.LostKeyboardFocus += (_, _) => Hover(false);
        card.MouseLeftButtonUp += async (_, e) => { if (e.OriginalSource is DependencyObject d && FindParent<ToggleButton>(d) != null) return; await LaunchAsync(t, Array.Empty<string>()); };
        card.KeyDown += async (_, e) => { if (e.Key is Key.Enter or Key.Space) { e.Handled = true; await LaunchAsync(t, Array.Empty<string>()); } };
        card.MouseRightButtonUp += (_, e) => { e.Handled = true; CardMenu(t, card); };
        // Files dropped on a card launch that tool with them.
        card.DragEnter += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { Hover(true); card.BorderThickness = new Thickness(2); e.Effects = DragDropEffects.Copy; e.Handled = true; } };
        card.DragOver += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } };
        card.DragLeave += (_, _) => { Hover(false); card.BorderThickness = new Thickness(1); };
        card.Drop += async (_, e) =>
        {
            card.BorderThickness = new Thickness(1); Hover(false);
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { e.Handled = true; await LaunchAsync(t, files); }
        };
        return card;
    }

    private void CardMenu(SuiteTool t, FrameworkElement target)
    {
        var m = new ContextMenu { PlacementTarget = target };
        void Item(string text, Action a) { var i = new MenuItem { Header = text }; i.Click += (_, _) => a(); m.Items.Add(i); }
        Item("Open", () => _ = LaunchAsync(t, Array.Empty<string>()));
        Item(ToolSuite.IsFavourite(t.Id) ? "Remove from favourites" : "Add to favourites", () => { ToolSuite.ToggleFavourite(t.Id); Render(); });
        if (t.WorkflowStep != null) Item("Start a workflow with this tool…", () => WorkflowWindow.Open(_main, null, Array.Empty<string>(), t.WorkflowStep));
        m.IsOpen = true;
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T) d = VisualTreeHelper.GetParent(d);
        return d as T;
    }

    // ------------------------------------------------------------------ workflows

    private WrapPanel WorkflowCards(IReadOnlyList<WorkflowDefinition> list, bool withCreate)
    {
        var wp = new WrapPanel();
        if (withCreate)
        {
            bool dark = ThemeService.IsDark;
            var create = new Border
            {
                Width = _cardWidth, Margin = new Thickness(0, 0, 16, 16), Padding = new Thickness(20, 18, 20, 18), CornerRadius = new CornerRadius(14), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(dark ? Color.FromRgb(0x4A, 0x2F, 0x29) : Color.FromRgb(0xFB, 0xE4, 0xDC)),
                BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(0x6B, 0x45, 0x3B) : Color.FromRgb(0xF2, 0xC9, 0xBB)), BorderThickness = new Thickness(1), Focusable = true,
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = "Create a workflow", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
            sp.Children.Add(new TextBlock { Text = "Chain your favourite tools into reusable steps — for example merge, number pages and compress — then run them on any files.", TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = R("TextSecondary"), Margin = new Thickness(0, 8, 0, 12) });
            sp.Children.Add(new TextBlock { Text = "Create workflow  ", FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), FontFamily = new FontFamily((FontFamily)Application.Current.FindResource("UiFont") + ", Segoe Fluent Icons") });
            create.Child = sp;
            create.MouseLeftButtonUp += (_, _) => WorkflowWindow.Open(_main, null, Array.Empty<string>());
            create.KeyDown += (_, e) => { if (e.Key == Key.Enter) WorkflowWindow.Open(_main, null, Array.Empty<string>()); };
            wp.Children.Add(create);
        }
        foreach (var w in list)
        {
            var wf = w;
            var card = new Border { Width = _cardWidth, Margin = new Thickness(0, 0, 16, 16), Padding = new Thickness(18, 16, 18, 16), CornerRadius = new CornerRadius(14), Background = R("CardBg"), BorderBrush = R("Separator"), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, AllowDrop = true };
            var dp = new DockPanel();
            var icon = Dashboard.Icon(wf.Icon, ToolSuite.CategoryColor(SuiteCategory.Workflows), null, 40);
            icon.Margin = new Thickness(0, 0, 12, 0);
            DockPanel.SetDock(icon, Dock.Left);
            dp.Children.Add(icon);
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = wf.Name, FontSize = 15.5, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis });
            var steps = string.Join("  →  ", wf.Steps.Select(s => WorkflowSteps.Find(s.Type)?.Title ?? s.Type));
            sp.Children.Add(new TextBlock { Text = steps, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = R("Accent"), Margin = new Thickness(0, 4, 0, 4) });
            sp.Children.Add(new TextBlock { Text = wf.Description, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = R("TextSecondary"), MaxHeight = 36, TextTrimming = TextTrimming.WordEllipsis });
            if (wf.BuiltIn) sp.Children.Add(new TextBlock { Text = "Template", FontSize = 11, Foreground = R("TextTertiary"), Margin = new Thickness(0, 4, 0, 0) });
            dp.Children.Add(sp);
            card.Child = dp;
            card.MouseEnter += (_, _) => card.Background = R("CardHover");
            card.MouseLeave += (_, _) => card.Background = R("CardBg");
            card.MouseLeftButtonUp += (_, _) => WorkflowWindow.Open(_main, wf, Array.Empty<string>());
            card.DragOver += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } };
            card.Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { e.Handled = true; WorkflowWindow.Open(_main, wf, files); } };
            wp.Children.Add(card);
        }
        return wp;
    }

    // ------------------------------------------------------------------ suggestions for the open document

    private void RefreshSuggestions()
    {
        var tab = _main.LastDocument;
        if (tab == null || tab.Document.IsDisposed) { _suggestions.Children.Clear(); _recFor = null; return; }
        if (_recFor == tab && _suggestions.Children.Count > 0) return;
        _recFor = tab;
        _recCts?.Cancel();
        var cts = _recCts = new CancellationTokenSource();
        var view = _main.ViewFor(tab);
        var selected = view?.ExplicitSelectedPages ?? Array.Empty<int>();
        bool imageSel = view?.HasSelectedImage == true;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            List<ToolSuite.Recommendation> recs;
            try { recs = await ToolSuite.RecommendAsync(tab, selected, imageSel, cts.Token); }
            catch { return; }
            if (cts.IsCancellationRequested) return;
            _suggestions.Children.Clear();
            if (recs.Count == 0) return;
            _suggestions.Children.Add(SectionTitle($"Suggested for “{tab.Document.DisplayName}”"));
            var wp = new WrapPanel();
            foreach (var r in recs)
            {
                var chip = new Border { CornerRadius = new CornerRadius(12), Background = R("AccentSoft"), Padding = new Thickness(12, 10, 14, 10), Margin = new Thickness(0, 0, 12, 12), Cursor = Cursors.Hand, MaxWidth = 380 };
                var dp = new DockPanel();
                var icon = Dashboard.ToolIcon(r.Tool, 30); icon.Margin = new Thickness(0, 0, 10, 0);
                DockPanel.SetDock(icon, Dock.Left); dp.Children.Add(icon);
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = r.Tool.Title, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
                sp.Children.Add(new TextBlock { Text = r.Reason, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary") });
                dp.Children.Add(sp);
                chip.Child = dp;
                var tool = r.Tool;
                chip.MouseLeftButtonUp += async (_, _) => await LaunchAsync(tool, Array.Empty<string>());
                wp.Children.Add(chip);
            }
            _suggestions.Children.Add(wp);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }
}
