using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;

namespace PdfStudio.Views;

public partial class HomeView : UserControl
{
    private readonly MainWindow _main;
    private string _page = "home";

    public HomeView(MainWindow main)
    {
        InitializeComponent();
        _main = main;
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f) { e.Handled = true; _ = _main.OpenFilesAsync(f); } };
        SizeChanged += (_, e) => SidebarColumn.Width = new GridLength(e.NewSize.Width < 820 ? 64 : 240); // narrow windows: icon-only sidebar
        AppServices.Recents.Changed += () => Dispatcher.BeginInvoke(() => { if (IsVisible) Refresh(); });
        Loaded += (_, _) => Refresh();
    }

    public void Refresh() => Show(_page);

    private void Nav_Checked(object s, RoutedEventArgs e)
    {
        // IsChecked="True" in the XAML raises this during InitializeComponent; Loaded draws the first page.
        if (_main == null || Page == null) return;
        Show((string)((FrameworkElement)s).Tag);
    }

    private void ILoveTools_Click(object s, RoutedEventArgs e) { ((RadioButton)s).IsChecked = false; _main.OpenToolsDashboard(); }

    private Button ILoveToolsButton()
    {
        var text = new TextBlock { FontWeight = FontWeights.SemiBold };
        text.Inlines.Add(new System.Windows.Documents.Run("i "));
        text.Inlines.Add(new System.Windows.Documents.Run("♥") { Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x38, 0x3B)) });
        text.Inlines.Add(new System.Windows.Documents.Run(" tools"));
        var b = new Button { Content = text, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 10, 0), ToolTip = "Every PDF tool in one place (Ctrl+T)" };
        System.Windows.Automation.AutomationProperties.SetName(b, "i love tools");
        b.Click += (_, _) => _main.OpenToolsDashboard();
        return b;
    }

    private void Show(string page)
    {
        _page = page;
        Page.Children.Clear();
        switch (page)
        {
            case "tools": BuildTools(); break;
            case "recents": BuildRecents(all: true); break;
            case "favorites": BuildFavorites(); break;
            default: BuildHome(); break;
        }
        Scroller.ScrollToTop();
    }

    // ------------------------------------------------------------------ pages

    private TextBlock Title(string t) => new() { Text = t, Style = (Style)FindResource("H1"), Margin = new Thickness(0, 0, 0, 18) };

    private FrameworkElement SectionHeader(string title, params (string text, Action action)[] links)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 30, 0, 12) };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < links.Length; i++)
        {
            if (i > 0) right.Children.Add(new Rectangle { Width = 1, Height = 16, Fill = (Brush)FindResource("Separator"), Margin = new Thickness(10, 0, 10, 0) });
            var (text, action) = links[i];
            var b = new Button { Content = text, Style = (Style)FindResource("LinkButton") };
            b.Click += (_, _) => action();
            right.Children.Add(b);
        }
        DockPanel.SetDock(right, Dock.Right);
        dp.Children.Add(right);
        dp.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2") });
        return dp;
    }

    private void BuildHome()
    {
        var head = new DockPanel();
        var customize = new Button { Content = "Customize", Padding = new Thickness(14, 6, 14, 6) };
        customize.Click += (_, _) => CustomizeTools();
        DockPanel.SetDock(customize, Dock.Right);
        head.Children.Add(customize);
        var tools = ILoveToolsButton();
        DockPanel.SetDock(tools, Dock.Right);
        head.Children.Add(tools);
        head.Children.Add(Title("Home"));
        Page.Children.Add(head);

        // Drop zone
        var dz = new Border
        {
            Background = (Brush)FindResource("DropZoneBg"), BorderBrush = (Brush)FindResource("DropZoneBorder"), BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(18), Padding = new Thickness(24, 34, 24, 30), Margin = new Thickness(0, 4, 0, 0),
        };
        // Dashed border via a Rectangle overlay.
        var grid = new Grid();
        var dash = new Rectangle { Stroke = (Brush)FindResource("DropZoneBorder"), StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 3 }, RadiusX = 16, RadiusY = 16, Margin = new Thickness(-2) };
        dz.BorderThickness = new Thickness(0);
        var inner = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        inner.Children.Add(new Image { Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/PDFStudio;component/Assets/AppIcon.png")), Width = 64, Height = 64, Opacity = 0.9 });
        var open = new Button { Content = "Open Files", Style = (Style)FindResource("AccentButton"), Margin = new Thickness(0, 16, 0, 8), Padding = new Thickness(22, 8, 22, 8), FontSize = 14 };
        open.Click += (_, _) => _ = _main.Tools.OpenAsync();
        inner.Children.Add(open);
        inner.Children.Add(new TextBlock { Text = "or drop PDFs, images or Office files here", Foreground = (Brush)FindResource("Accent"), HorizontalAlignment = HorizontalAlignment.Center, FontSize = 13 });
        grid.Children.Add(dash);
        grid.Children.Add(inner);
        dz.Child = grid;
        Page.Children.Add(dz);

        Page.Children.Add(SectionHeader("Tools for You", ("View All", () => NavTo("tools"))));
        var fav = AppServices.Settings.FavoriteTools.Select(id => ToolCatalog.All.FirstOrDefault(t => t.Id == id)).Where(t => t != null).Take(6)!;
        Page.Children.Add(ToolRow(fav!));

        BuildRecents(all: false);
        var favs = AppServices.Recents.Favorites;
        if (favs.Count > 0)
        {
            Page.Children.Add(SectionHeader("Favorites"));
            Page.Children.Add(FileRow(favs.Select(f => f.Path)));
        }
    }

    private void NavTo(string tag)
    {
        foreach (var rb in Nav.Children.OfType<RadioButton>()) if ((string)rb.Tag == tag) rb.IsChecked = true;
    }

    private WrapPanel ToolRow(IEnumerable<ToolDef> tools)
    {
        var wp = new WrapPanel();
        foreach (var t in tools) wp.Children.Add(ToolCard(t));
        return wp;
    }

    private Button ToolCard(ToolDef t)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var tile = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Background = t.Tile, HorizontalAlignment = HorizontalAlignment.Center };
        tile.Child = new TextBlock { Text = t.Glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 22, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(tile);
        sp.Children.Add(new TextBlock { Text = t.Title, Margin = new Thickness(8, 12, 8, 0), FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("TextPrimary") });
        var b = new Button { Style = (Style)FindResource("ToolCard"), Content = sp, ToolTip = t.Description ?? t.Title };
        b.Click += (_, _) => _ = _main.Tools.RunAsync(t.Id);
        AutomationProperties(b, t.Title);
        return b;
    }

    private static void AutomationProperties(UIElement e, string name) => System.Windows.Automation.AutomationProperties.SetName(e, name);

    private void BuildTools()
    {
        var head = new DockPanel();
        Page.Children.Add(Title("Tools to get started"));
        var banner = new Border { Background = (Brush)FindResource("AccentSoft"), CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 16), Cursor = Cursors.Hand };
        var bt = new DockPanel();
        var open = ILoveToolsButton(); DockPanel.SetDock(open, Dock.Right); bt.Children.Add(open);
        bt.Children.Add(new TextBlock { Text = "All 30+ PDF tools — merge, split, compress, convert, PDF/A, repair, forms, workflows — are in i ♡ tools.", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("TextPrimary") });
        banner.Child = bt;
        Page.Children.Add(banner);
        foreach (var g in ToolCatalog.ByCategory)
        {
            Page.Children.Add(new TextBlock { Text = g.Key, Style = (Style)FindResource("H2"), Margin = new Thickness(0, 18, 0, 12) });
            Page.Children.Add(ToolRow(g));
        }
    }

    private void BuildRecents(bool all)
    {
        var items = AppServices.Recents.Items.Where(r => File.Exists(r.Path)).ToList();
        if (all) Page.Children.Add(Title("Recents"));
        if (!all) Page.Children.Add(SectionHeader("Recents", ("Clear All", () => { if (Ui.Confirm("Clear recent files?", "Favourites are kept.")) { AppServices.Recents.ClearRecents(); Refresh(); } }), ("View All", () => NavTo("recents"))));
        if (items.Count == 0) { Page.Children.Add(new TextBlock { Text = "Documents you open appear here.", Foreground = (Brush)FindResource("TextSecondary"), FontSize = 13 }); return; }
        Page.Children.Add(FileRow(items.Take(all ? 200 : 8).Select(r => r.Path), all));
    }

    private void BuildFavorites()
    {
        Page.Children.Add(Title("Favorites"));
        var favs = AppServices.Recents.Favorites;
        if (favs.Count == 0) Page.Children.Add(new TextBlock { Text = "Right-click a recent document and choose “Add to Favorites”.", Foreground = (Brush)FindResource("TextSecondary") });
        else Page.Children.Add(FileRow(favs.Select(f => f.Path), true));
    }

    private FrameworkElement FileRow(IEnumerable<string> paths, bool wrap = true)
    {
        var panel = new WrapPanel();
        foreach (var path in paths)
        {
            var rec = AppServices.Recents.Get(path);
            var img = new Image { Width = 112, Height = 150, Stretch = Stretch.Uniform };
            var frame = new Border { Width = 124, Height = 160, Background = (Brush)FindResource("CardBg"), CornerRadius = new CornerRadius(6), Child = img, Padding = new Thickness(6) };
            var sp = new StackPanel { Width = 150 };
            sp.Children.Add(frame);
            sp.Children.Add(new TextBlock { Text = System.IO.Path.GetFileNameWithoutExtension(path), FontSize = 13.5, Margin = new Thickness(0, 8, 0, 0), TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (Brush)FindResource("TextPrimary") });
            sp.Children.Add(new TextBlock { Text = rec?.OpenedAt.ToString("d") ?? "", FontSize = 12, TextAlignment = TextAlignment.Center, Foreground = (Brush)FindResource("TextSecondary") });
            var b = new Button { Content = sp, Margin = new Thickness(0, 0, 18, 18), Background = Brushes.Transparent, BorderThickness = new Thickness(0), ToolTip = path, Padding = new Thickness(4) };
            b.Click += (_, _) => _ = _main.OpenFilesAsync(new[] { path });
            var menu = new ContextMenu();
            void Item(string header, Action a) { var mi = new MenuItem { Header = header }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
            bool isFav = rec?.Favorite == true;
            Item(isFav ? "Remove from Favorites" : "Add to Favorites", () => { AppServices.Recents.SetFavorite(path, !isFav); Refresh(); });
            Item($"Show in {AppServices.Finder.Label}", () => _ = AppServices.Finder.RevealAsync(path));
            Item("Remove from Recents", () => { AppServices.Recents.Remove(path); Refresh(); });
            b.ContextMenu = menu;
            panel.Children.Add(b);
            _ = LoadThumb(path, img);
        }
        return panel;
    }

    private static async Task LoadThumb(string path, Image img) => img.Source = await AppServices.RecentThumbs.GetAsync(path);

    private void CustomizeTools()
    {
        var f = new FormDialog("Customize Tools for You", "Choose up to six tools to show on Home.", "Save");
        foreach (var t in ToolCatalog.All) f.Check(t.Id, t.Title, AppServices.Settings.FavoriteTools.Contains(t.Id));
        f.Validate = d => ToolCatalog.All.Count(t => d.Bool(t.Id)) > 6 ? "Choose at most six tools." : null;
        if (!f.Show()) return;
        AppServices.Settings.FavoriteTools = ToolCatalog.All.Where(t => f.Bool(t.Id)).Select(t => t.Id).ToList();
        AppServices.Settings.Save();
        Refresh();
    }

    private void Settings_Click(object s, RoutedEventArgs e) { ((RadioButton)s).IsChecked = false; new SettingsWindow { Owner = _main }.ShowDialog(); Refresh(); }
    private void Ai_Click(object s, RoutedEventArgs e) { ((RadioButton)s).IsChecked = false; new SettingsWindow("ai") { Owner = _main }.ShowDialog(); }
    private void Help_Click(object s, RoutedEventArgs e) { ((RadioButton)s).IsChecked = false; new SettingsWindow("about") { Owner = _main }.ShowDialog(); }
}
