using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Services;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;
using PdfStudio.Views;

namespace PdfStudio;

public partial class MainWindow : Window
{
    public ObservableCollection<TabViewModel> Tabs { get; } = new();
    private readonly Dictionary<TabViewModel, FrameworkElement> _views = new();
    private readonly HomeTab _home = new();
    private TabViewModel? _selected;
    public ToolRunner Tools { get; }
    public static MainWindow? Instance { get; private set; }

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;
        Tools = new ToolRunner(this);
        Tabs.Add(_home);
        _views[_home] = new HomeView(this);
        Host.Children.Add(_views[_home]);
        Tabs.CollectionChanged += (_, _) => RebuildTabStrip();
        Select(_home);
        TaskList.ItemsSource = AppServices.Tasks.Tasks;
        AppServices.Tasks.Tasks.CollectionChanged += (_, _) => UpdateTasksButton();
        AppServices.Tasks.TaskFinished += t =>
        {
            UpdateTasksButton();
            if (t.State == TaskState.Completed) ShowToast($"{t.Title} — done");
            else if (t.State == TaskState.Failed) ShowToast($"{t.Title} failed: {t.Error}");
        };
        StateChanged += (_, _) => { MaxButton.Content = WindowState == WindowState.Maximized ? "" : ""; Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0); };
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark);
        RestoreWindowBounds();
        Closing += OnClosing;
        Drop += OnDropFiles;
        PreviewKeyDown += OnKeys;
        // Crash-recovery snapshots of edited documents every 2 minutes (background).
        var timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMinutes(2), System.Windows.Threading.DispatcherPriority.Background, (_, _) => SnapshotDirty(), Dispatcher);
        if (AppServices.Settings.CrashRecovery) timer.Start();
    }

    public TabViewModel? SelectedTab => _selected;
    public DocumentTab? CurrentDocument => _selected as DocumentTab;
    public DocumentView? CurrentView => CurrentDocument != null && _views.TryGetValue(CurrentDocument, out var v) ? v as DocumentView : null;
    public IEnumerable<DocumentTab> Documents => Tabs.OfType<DocumentTab>();

    // ------------------------------------------------------------------ tabs

    private void RebuildTabStrip()
    {
        var items = new List<FrameworkElement>();
        foreach (var t in Tabs)
        {
            var tab = t;
            bool sel = tab == _selected;
            if (tab.IsHome)
            {
                var hb = new Button { Style = (Style)FindResource("ToolbarButton"), Content = new TextBlock { Text = Infrastructure.Glyphs.Home, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15 }, ToolTip = "Home", Height = 34, Width = 40 };
                if (sel) hb.Background = (Brush)FindResource("TabActiveBg");
                hb.Click += (_, _) => Select(tab);
                items.Add(hb);
                continue;
            }
            var title = new TextBlock { Foreground = (Brush)FindResource("TitleBarFg"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 };
            title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(TabViewModel.Title)) { Source = tab });
            var close = new Button { Style = (Style)FindResource("ToolbarButton"), Content = "", FontSize = 9, Width = 22, Height = 22, Margin = new Thickness(10, 0, 0, 0), ToolTip = "Close tab (Ctrl+W)" };
            close.Click += (_, e) => { e.Handled = true; _ = CloseTabAsync(tab); };
            var dp = new DockPanel();
            DockPanel.SetDock(close, Dock.Right);
            dp.Children.Add(close); dp.Children.Add(title);
            var border = new Border
            {
                Child = dp, Padding = new Thickness(14, 0, 6, 0), Height = 34, MinWidth = 160, Margin = new Thickness(2, 5, 0, 5), CornerRadius = new CornerRadius(8),
                Background = sel ? (Brush)FindResource("TabActiveBg") : Brushes.Transparent, ToolTip = tab.ToolTip, Cursor = Cursors.Hand,
            };
            border.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) Select(tab); };
            border.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) _ = CloseTabAsync(tab); };
            border.MouseEnter += (_, _) => { if (tab != _selected) border.Background = (Brush)FindResource("TabHoverBg"); };
            border.MouseLeave += (_, _) => { if (tab != _selected) border.Background = Brushes.Transparent; };
            items.Add(border);
        }
        TabStrip.ItemsSource = items;
    }

    /// <summary>The document most recently shown (the i ♡ tools tab uses it as the default input).</summary>
    public DocumentTab? LastDocument => _lastDocument != null && Tabs.Contains(_lastDocument) ? _lastDocument : Documents.LastOrDefault();
    private DocumentTab? _lastDocument;

    public DocumentView? ViewFor(DocumentTab tab) => _views.TryGetValue(tab, out var v) ? v as DocumentView : null;

    /// <summary>Opens (or switches to) the i ♡ tools tab.</summary>
    public void OpenToolsDashboard()
    {
        var tab = Tabs.OfType<ToolsTab>().FirstOrDefault();
        if (tab == null)
        {
            tab = new ToolsTab();
            var view = new ToolsDashboard(this);
            _views[tab] = view;
            Host.Children.Add(view);
            Tabs.Insert(1, tab);
        }
        Select(tab);
    }

    public void Select(TabViewModel tab)
    {
        if (tab is DocumentTab dt) _lastDocument = dt;
        _selected = tab;
        foreach (var (t, v) in _views) v.Visibility = t == tab ? Visibility.Visible : Visibility.Collapsed;
        if (_views.TryGetValue(tab, out var view)) { if (view is DocumentView dv) dv.Activated(); else if (view is HomeView hv) hv.Refresh(); else if (view is ToolsDashboard td) td.Refresh(); }
        Title = tab is DocumentTab d ? $"{d.Document.DisplayName} — PDF Studio" : "PDF Studio";
        RebuildTabStrip();
    }

    public async Task<bool> CloseTabAsync(TabViewModel tab)
    {
        if (tab is ToolsTab)
        {
            if (_views.TryGetValue(tab, out var tv)) { Host.Children.Remove(tv); _views.Remove(tab); }
            Tabs.Remove(tab);
            Select(LastDocument as TabViewModel ?? _home);
            return true;
        }
        if (tab is not DocumentTab d) return false;
        if (d.Document.IsDirty && AppServices.Settings.ConfirmBeforeClosingUnsaved)
        {
            Select(d);
            int r = Ui.Message("Save changes?", $"“{d.Document.DisplayName}” has unsaved changes.", "Save", "Don't Save", "Cancel");
            if (r == 2 || r < 0) return false;
            if (r == 0 && !await ((DocumentView)_views[d]).SaveAsync()) return false;
        }
        if (_views.TryGetValue(d, out var v)) { (v as DocumentView)?.Detach(); Host.Children.Remove(v); _views.Remove(d); }
        if (d.Document.FilePath != null) AppServices.Recents.Touch(d.Document.FilePath, AppServices.Settings.RecentFilesLimit, d.CurrentPage);
        int i = Tabs.IndexOf(d);
        Tabs.Remove(d);
        d.Dispose();
        Select(Tabs.Count > 1 ? Tabs[Math.Clamp(i, 1, Tabs.Count - 1)] : _home);
        return true;
    }

    // ------------------------------------------------------------------ opening

    public async Task OpenFilesAsync(IEnumerable<string> paths, int? goToPage = null)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (Directory.Exists(path)) continue;
            if (ext != ".pdf" && !IsPdf(path))
            {
                await Tools.ConvertAndOpenAsync(new[] { path });
                continue;
            }
            var existing = Documents.FirstOrDefault(t => string.Equals(t.Document.FilePath, System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
            if (existing != null) { Select(existing); continue; }
            var doc = await OpenWithPasswordAsync(path);
            if (doc == null) continue;
            var recent = AppServices.Recents.Get(doc.FilePath!);
            AddDocument(doc, goToPage ?? recent?.LastPage);
            AppServices.Recents.Touch(doc.FilePath!, AppServices.Settings.RecentFilesLimit);
        }
    }

    private static bool IsPdf(string path)
    {
        try { using var f = File.OpenRead(path); var b = new byte[5]; return f.Read(b) == 5 && System.Text.Encoding.ASCII.GetString(b) == "%PDF-"; } catch { return false; }
    }

    public async Task<PdfDocument?> OpenWithPasswordAsync(string path)
    {
        string? password = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { return await Task.Run(() => PdfDocument.Open(path, password, progressivePageSizes: true)); }
            catch (PdfPasswordRequiredException ex)
            {
                password = Ui.Password(ex.WrongPassword ? "Incorrect password" : "Password required", $"“{System.IO.Path.GetFileName(path)}” is protected. Enter the password to open it.");
                if (password == null) return null;
            }
            catch (Exception ex) { Ui.Message("Can't open file", $"{System.IO.Path.GetFileName(path)}\n\n{ex.Message}"); return null; }
        }
        return null;
    }

    public DocumentTab AddDocument(PdfDocument doc, int? page = null)
    {
        AppServices.Hub.Register(doc);
        var tab = new DocumentTab(doc);
        var view = new DocumentView(this, tab);
        _views[tab] = view;
        Host.Children.Add(view);
        Tabs.Add(tab);
        Select(tab);
        if (page is > 0) view.GoToPageWhenReady(page.Value);
        return tab;
    }

    private void OnDropFiles(object sender, DragEventArgs e)
    {
        if (e.Handled || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        _ = OpenFilesAsync(files);
    }

    // ------------------------------------------------------------------ keys

    private void OnKeys(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl && e.Key == Key.O) { _ = Tools.OpenAsync(); e.Handled = true; }
        else if (ctrl && !shift && e.Key == Key.T) { OpenToolsDashboard(); e.Handled = true; }
        else if (ctrl && e.Key == Key.W && CurrentDocument != null) { _ = CloseTabAsync(CurrentDocument); e.Handled = true; }
        else if (ctrl && e.Key == Key.Tab && Tabs.Count > 1) { int i = Tabs.IndexOf(_selected!); Select(Tabs[((shift ? i - 1 : i + 1) + Tabs.Count) % Tabs.Count]); e.Handled = true; }
        else if (e.Key == Key.F11) { ToggleFullScreen(); e.Handled = true; }
        else if (ctrl && e.Key == Key.OemComma) { new SettingsWindow { Owner = this }.ShowDialog(); e.Handled = true; }
    }

    private WindowState _preFull;
    private void ToggleFullScreen()
    {
        if (WindowStyle == WindowStyle.None && ResizeMode == ResizeMode.NoResize) { ResizeMode = ResizeMode.CanResize; WindowStyle = WindowStyle.SingleBorderWindow; WindowState = _preFull; }
        else { _preFull = WindowState; WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized; }
    }

    // ------------------------------------------------------------------ chrome

    private void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object s, RoutedEventArgs e) => Close();
    private void NewTab_Click(object s, RoutedEventArgs e) => _ = Tools.OpenAsync();

    private void UpdateTasksButton()
    {
        TasksButton.Visibility = AppServices.Tasks.Tasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TasksDot.Visibility = AppServices.Tasks.ActiveCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Tasks_Click(object s, RoutedEventArgs e) => TasksPopup.IsOpen = !TasksPopup.IsOpen;
    private void ClearTasks_Click(object s, RoutedEventArgs e) { AppServices.Tasks.ClearFinished(); UpdateTasksButton(); }
    private void CancelTask_Click(object s, RoutedEventArgs e) => ((s as FrameworkElement)?.Tag as BackgroundTask)?.Cancel();
    private void OpenOutput_Click(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is not string p) return;
        if (p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _ = OpenFilesAsync(new[] { p });
        else try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch (Exception ex) { Ui.Error("Can't open", ex); }
    }
    private void RevealOutput_Click(object s, RoutedEventArgs e) { if ((s as FrameworkElement)?.Tag is string p) _ = AppServices.Finder.RevealAsync(p); }

    public void ShowToast(string text, double seconds = 3.2)
    {
        ToastText.Text = text;
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(seconds + 0.35))));
        Toast.BeginAnimation(OpacityProperty, a);
    }

    // ------------------------------------------------------------------ lifetime

    private void RestoreWindowBounds()
    {
        var s = AppServices.Settings;
        var wa = SystemParameters.WorkArea;
        if (s.WindowWidth is { } w && s.WindowHeight is { } h && s.WindowLeft is { } l && s.WindowTop is { } t
            && l < SystemParameters.VirtualScreenWidth - 100 && t < SystemParameters.VirtualScreenHeight - 100 && l + w > 100 && t > -20)
        { Left = l; Top = t; Width = Math.Min(w, SystemParameters.VirtualScreenWidth); Height = Math.Min(h, SystemParameters.VirtualScreenHeight); WindowStartupLocation = WindowStartupLocation.Manual; }
        else { Width = Math.Min(1360, wa.Width * 0.9); Height = Math.Min(880, wa.Height * 0.9); WindowStartupLocation = WindowStartupLocation.CenterScreen; }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private bool _closingConfirmed;
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingConfirmed) return;
        e.Cancel = true;
        AppServices.Settings.OpenTabs = Documents.Select(d => d.Document.FilePath).OfType<string>().Distinct().ToList();
        foreach (var d in Documents.ToList())
            if (!await CloseTabAsync(d)) return;
        var s = AppServices.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        var rb = RestoreBounds;
        s.WindowLeft = rb.Left; s.WindowTop = rb.Top; s.WindowWidth = rb.Width; s.WindowHeight = rb.Height;
        if (s.ClearRecentsOnExit) AppServices.Recents.ClearRecents();
        try { s.Save(); } catch { }
        _closingConfirmed = true;
        await AppServices.Finder.DisposeAsync();
        await AppServices.Dialogs.DisposeAsync();
        Application.Current.Shutdown();
    }

    private void SnapshotDirty()
    {
        foreach (var d in Documents.Where(d => d.Document.IsDirty).ToList())
            Task.Run(() => { try { RecoveryService.Snapshot(d.Document); } catch { } });
    }

    public void ActivateFromOtherInstance(string[] args)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;
        if (args.Length > 0) _ = OpenFilesAsync(args);
    }
}
