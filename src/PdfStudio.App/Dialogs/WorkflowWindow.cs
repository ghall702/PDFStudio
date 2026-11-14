using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Services;
using PdfStudio.Core.Tools;
using PdfStudio.Core.Workflows;
using PdfStudio.Services;
using PdfStudio.Views;

namespace PdfStudio.Dialogs;

/// <summary>
/// Visual workflow builder and runner: pick or create a workflow, add/reorder/configure steps, save, rename, duplicate,
/// then run it on files with per-step progress, cancellation, error review and result links. Uses the shared engine
/// (<see cref="WorkflowRunner"/>) — no tool is re-implemented here.
/// </summary>
public sealed class WorkflowWindow : Window
{
    private static WorkflowWindow? _open;

    public static void Open(MainWindow main, WorkflowDefinition? select, IReadOnlyList<string> files, string? startWithStep = null)
    {
        if (_open == null || !_open.IsLoaded) { _open = new WorkflowWindow(main); _open.Show(); }
        else _open.Activate();
        if (startWithStep != null)
        {
            var wf = new WorkflowDefinition { Name = _open._store.UniqueName((WorkflowSteps.Find(startWithStep)?.Title ?? "New") + " workflow"), Steps = { WorkflowSteps.Create(startWithStep), WorkflowSteps.Create("save") } };
            _open._store.Save(wf);
            _open.SelectWorkflow(wf);
        }
        else if (select != null) _open.SelectWorkflow(_open._store.All.FirstOrDefault(w => w.Id == select.Id) ?? select);
        else if (files.Count == 0 && select == null) _open.NewWorkflow();
        if (files.Count > 0) _open.AddFiles(files);
    }

    private readonly MainWindow _main;
    private readonly WorkflowStore _store = new();
    private WorkflowDefinition? _wf;
    private readonly ListBox _list = new();
    private readonly StackPanel _editor = new();
    private readonly StackPanel _runPanel = new();
    private readonly List<string> _files = new();
    private readonly Dictionary<string, string> _passwords = new(StringComparer.OrdinalIgnoreCase);
    private string? _folder;
    private BackgroundTask? _task;

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    private WorkflowWindow(MainWindow main)
    {
        _main = main;
        Owner = main;
        Title = "Workflows — i ♡ tools";
        Background = R("PanelBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        UseLayoutRounding = true;
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(1180, wa.Width - 40); Height = Math.Min(800, wa.Height - 40);
        MinWidth = 560; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AllowDrop = true;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });

        // Library
        var lib = new DockPanel { Background = R("SidebarBg") };
        var libHead = new StackPanel { Margin = new Thickness(14, 16, 14, 8) };
        libHead.Children.Add(new TextBlock { Text = "Workflows", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
        var libButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Button Lb(string text, Action a) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 4, 10, 4) }; b.Click += (_, _) => a(); libButtons.Children.Add(b); return b; }
        Lb("New", NewWorkflow);
        Lb("Duplicate", () => { if (_wf != null) SelectWorkflow(_store.Duplicate(_wf)); });
        Lb("Rename", Rename);
        Lb("Delete", Delete);
        libHead.Children.Add(libButtons);
        DockPanel.SetDock(libHead, Dock.Top);
        lib.Children.Add(libHead);
        _list.Background = Brushes.Transparent; _list.BorderThickness = new Thickness(0);
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is ListBoxItem { Tag: WorkflowDefinition w } && w != _wf) { _wf = w; RenderEditor(); RenderRun(); } };
        lib.Children.Add(_list);
        grid.Children.Add(lib);

        var editorScroll = new ScrollViewer { Content = new Border { Padding = new Thickness(24, 18, 18, 24), Child = _editor }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(editorScroll, 1);
        grid.Children.Add(editorScroll);
        var runScroll = new ScrollViewer { Content = new Border { Padding = new Thickness(18, 18, 24, 24), Child = _runPanel }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = R("ContentBg") };
        Grid.SetColumn(runScroll, 2);
        grid.Children.Add(runScroll);
        Content = grid;

        // Narrow windows: hide the library column.
        SizeChanged += (_, _) => grid.ColumnDefinitions[0].Width = new GridLength(ActualWidth < 900 ? 0 : 250);
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f) { e.Handled = true; AddFiles(f); } };
        Closed += (_, _) => { if (_open == this) _open = null; };
        RefreshList();
        SelectWorkflow(_store.All.First());
    }

    // ------------------------------------------------------------------ library

    private void RefreshList()
    {
        _list.Items.Clear();
        void Header(string t) => _list.Items.Add(new ListBoxItem { Content = new TextBlock { Text = t.ToUpperInvariant(), Style = (Style)Application.Current.FindResource("PanelSectionHeader") }, IsEnabled = false, Focusable = false });
        if (_store.User.Count > 0) Header("My workflows");
        foreach (var w in _store.User) _list.Items.Add(Item(w));
        Header("Templates");
        foreach (var w in WorkflowTemplates.BuiltIn) _list.Items.Add(Item(w));
    }

    private ListBoxItem Item(WorkflowDefinition w)
    {
        var dp = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
        var icon = new TextBlock { Text = w.Icon, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 15, Foreground = new SolidColorBrush(ToolSuite.CategoryColor(SuiteCategory.Workflows)), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        dp.Children.Add(icon);
        dp.Children.Add(new TextBlock { Text = w.Name, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
        return new ListBoxItem { Content = dp, Tag = w, Padding = new Thickness(10, 7, 10, 7) };
    }

    private void SelectWorkflow(WorkflowDefinition w)
    {
        _wf = w;
        RefreshList();
        foreach (ListBoxItem i in _list.Items) if (i.Tag is WorkflowDefinition x && x.Id == w.Id) { _list.SelectedItem = i; break; }
        RenderEditor();
        RenderRun();
    }

    private void NewWorkflow()
    {
        var wf = new WorkflowDefinition { Name = _store.UniqueName("New workflow"), Steps = { WorkflowSteps.Create("save") } };
        _store.Save(wf);
        SelectWorkflow(wf);
    }

    private void Rename()
    {
        if (_wf == null || _wf.BuiltIn) { Ui.Info("Templates", "Templates can't be renamed. Duplicate it to make your own copy."); return; }
        var n = Ui.Prompt("Rename workflow", "Name", _wf.Name);
        if (string.IsNullOrWhiteSpace(n)) return;
        _wf.Name = n.Trim(); _store.Save(_wf); SelectWorkflow(_wf);
    }

    private void Delete()
    {
        if (_wf == null || _wf.BuiltIn) return;
        if (!Ui.Confirm("Delete workflow?", $"“{_wf.Name}” will be deleted.", "Delete")) return;
        _store.Delete(_wf.Id);
        SelectWorkflow(_store.All.First());
    }

    private void Changed() { if (_wf != null && !_wf.BuiltIn) _store.Save(_wf); RenderEditor(); RenderRun(); }

    // ------------------------------------------------------------------ editor

    private void RenderEditor()
    {
        _editor.Children.Clear();
        if (_wf == null) return;
        var wf = _wf;
        bool ro = wf.BuiltIn;
        var head = new DockPanel();
        var icon = Dashboard.Icon(wf.Icon, ToolSuite.CategoryColor(SuiteCategory.Workflows), null, 40);
        icon.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        if (ro)
        {
            var dup = Ui.Btn("Duplicate to customise", true);
            dup.Click += (_, _) => SelectWorkflow(_store.Duplicate(wf));
            DockPanel.SetDock(dup, Dock.Right);
            head.Children.Add(dup);
            head.Children.Add(new TextBlock { Text = wf.Name, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            var name = new TextBox { Text = wf.Name, FontSize = 18, FontWeight = FontWeights.SemiBold };
            name.LostFocus += (_, _) => { if (name.Text.Trim().Length > 0 && name.Text != wf.Name) { wf.Name = name.Text.Trim(); _store.Save(wf); RefreshList(); } };
            head.Children.Add(name);
        }
        _editor.Children.Add(head);
        if (ro) _editor.Children.Add(new TextBlock { Text = wf.Description, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 8, 0, 0) });
        else
        {
            var desc = new TextBox { Text = wf.Description, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 44, Margin = new Thickness(0, 8, 0, 0), ToolTip = "Description" };
            desc.LostFocus += (_, _) => { if (desc.Text != wf.Description) { wf.Description = desc.Text; _store.Save(wf); } };
            _editor.Children.Add(desc);
        }
        _editor.Children.Add(new TextBlock { Text = "STEPS", Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 18, 0, 8) });
        for (int i = 0; i < wf.Steps.Count; i++)
        {
            var step = wf.Steps[i]; int idx = i;
            var type = WorkflowSteps.Find(step.Type);
            var card = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 4), Opacity = step.Enabled ? 1 : 0.55 };
            var dp = new DockPanel();
            var num = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = R("AccentSoft"), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = (idx + 1).ToString(), FontWeight = FontWeights.Bold, Foreground = R("Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            DockPanel.SetDock(num, Dock.Left);
            dp.Children.Add(num);
            if (!ro)
            {
                var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
                void T(string glyph, string tip, Action a) { var b = new Button { Content = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), ToolTip = tip, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, Margin = new Thickness(2, 0, 0, 0), FontSize = 11 }; b.Click += (_, _) => a(); tools.Children.Add(b); }
                if (type?.Options.Count > 0) T("", "Configure", () => Configure(step));
                T("", "Move up", () => { if (idx > 0) { (wf.Steps[idx - 1], wf.Steps[idx]) = (wf.Steps[idx], wf.Steps[idx - 1]); Changed(); } });
                T("", "Move down", () => { if (idx < wf.Steps.Count - 1) { (wf.Steps[idx + 1], wf.Steps[idx]) = (wf.Steps[idx], wf.Steps[idx + 1]); Changed(); } });
                T(step.Enabled ? "" : "", step.Enabled ? "Skip this step" : "Use this step", () => { step.Enabled = !step.Enabled; Changed(); });
                T("", "Delete step", () => { wf.Steps.RemoveAt(idx); Changed(); });
                DockPanel.SetDock(tools, Dock.Right);
                dp.Children.Add(tools);
            }
            var info = new StackPanel();
            // Icon and title in separate runs: the icon font maps ordinary letters to placeholder glyphs, so a combined
            // font family drew the title as boxes.
            var heading = new TextBlock { FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") };
            if (!string.IsNullOrEmpty(type?.Glyph))
                heading.Inlines.Add(new System.Windows.Documents.Run(type!.Glyph + "  ") { FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontWeight = FontWeights.Normal, BaselineAlignment = BaselineAlignment.Center });
            heading.Inlines.Add(new System.Windows.Documents.Run(type?.Title ?? step.Type));
            info.Children.Add(heading);
            var summary = type?.Summarise(step) ?? "";
            if (summary.Length > 0) info.Children.Add(new TextBlock { Text = summary, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 2, 0, 0) });
            else if (type != null) info.Children.Add(new TextBlock { Text = type.Description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 2, 0, 0) });
            if (type?.NeedsOcr == true && AppServices.Ocr == null) info.Children.Add(new TextBlock { Text = "No OCR engine on this PC: this step will fail.", FontSize = 11.5, Foreground = R("Warning") });
            dp.Children.Add(info);
            card.Child = dp;
            if (!ro) card.MouseLeftButtonUp += (_, e) => { if (e.ClickCount == 2 && type?.Options.Count > 0) Configure(step); };
            _editor.Children.Add(card);
            if (idx < wf.Steps.Count - 1) _editor.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), HorizontalAlignment = HorizontalAlignment.Center, Foreground = R("TextTertiary"), Margin = new Thickness(0, 0, 0, 4) });
        }
        if (!ro)
        {
            var add = new Button { Content = "＋  Add step", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
            add.Click += (_, _) => AddStepMenu(add);
            _editor.Children.Add(add);
        }
    }

    private void AddStepMenu(FrameworkElement target)
    {
        var m = new ContextMenu { PlacementTarget = target, MaxHeight = 520 };
        void Group(string title, params string[] ids)
        {
            m.Items.Add(new MenuItem { Header = title, IsEnabled = false, FontWeight = FontWeights.SemiBold });
            foreach (var id in ids)
            {
                var t = WorkflowSteps.Find(id)!;
                var item = new MenuItem { Header = t.Title, ToolTip = t.Description, Icon = new TextBlock { Text = t.Glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont") } };
                item.Click += (_, _) =>
                {
                    var step = WorkflowSteps.Create(id);
                    int at = _wf!.Steps.FindLastIndex(s => s.Type == "save");
                    if (at < 0 || id == "save") _wf.Steps.Add(step); else _wf.Steps.Insert(at, step);
                    Changed();
                    if (t.Options.Any(o => o.Kind is OptionKind.Password)) Configure(step);
                };
                m.Items.Add(item);
            }
        }
        Group("Organise", "merge", "remove-pages", "keep-pages", "rotate", "split", "page-numbers");
        Group("Optimise", "compress", "repair", "pdfa", "flatten");
        Group("Convert", "images-to-pdf", "office-to-pdf", "to-word", "to-excel", "to-pptx", "to-markdown", "to-text", "to-images");
        Group("Edit & security", "watermark", "protect", "unlock", "strip-metadata");
        Group("Intelligence", "ocr");
        Group("Finish", "save");
        m.IsOpen = true;
    }

    private void Configure(WorkflowStep step)
    {
        var type = WorkflowSteps.Find(step.Type);
        if (type == null) return;
        var f = new FormDialog(type.Title, type.Description, "Done");
        foreach (var o in type.Options)
        {
            var v = step.Get(o.Key, o.Default);
            switch (o.Kind)
            {
                case OptionKind.Choice: f.Choice(o.Key, o.Label, o.Choices ?? Array.Empty<string>(), v, o.Help); break;
                case OptionKind.Bool: f.Check(o.Key, o.Label, v == "true", o.Help); break;
                case OptionKind.Number: f.Number(o.Key, o.Label, double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0, 0, 10000, o.Help); break;
                case OptionKind.Password: f.PasswordField(o.Key, o.Label, (o.Help ?? "") + (step.Get(o.Key).Length > 0 ? " A password is set; leave empty to keep it." : "")); break;
                case OptionKind.Folder: f.FilePicker(o.Key, o.Label, v, async () => await AppServices.Dialogs.PickFolderAsync(this, o.Label, v.Length > 0 ? v : null), o.Help); break;
                default: f.TextField(o.Key, o.Label, v, o.Help); break;
            }
        }
        if (!f.Show()) return;
        foreach (var o in type.Options)
        {
            var nv = o.Kind == OptionKind.Number ? f.Num(o.Key).ToString(System.Globalization.CultureInfo.InvariantCulture) : o.Kind == OptionKind.Bool ? (f.Bool(o.Key) ? "true" : "false") : f.Str(o.Key);
            if (o.Kind == OptionKind.Password && nv.Length == 0) continue;
            step.Options[o.Key] = nv;
        }
        Changed();
    }

    // ------------------------------------------------------------------ run

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths.Where(File.Exists))
        {
            if (_files.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;
            if (p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && PdfSecurity.IsProtected(p) && _wf?.Steps.Any(s => s.Type == "unlock" && s.Get("password").Length > 0) != true)
            {
                var pw = Ui.Password("Password required", $"“{Path.GetFileName(p)}” is password-protected. Enter its password so the workflow can use it.");
                if (pw == null) continue;
                try { using var _ = PdfDocument.Open(p, pw); _passwords[p] = pw; } catch { Ui.Info("Wrong password", "That password didn't open the file."); continue; }
            }
            _files.Add(p);
        }
        _folder ??= _files.Count > 0 ? Path.GetDirectoryName(_files[0]) : null;
        RenderRun();
    }

    private void RenderRun(WorkflowRunResult? result = null)
    {
        _runPanel.Children.Clear();
        _runPanel.Children.Add(new TextBlock { Text = "Run", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
        _runPanel.Children.Add(new TextBlock { Text = "FILES", Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 12, 0, 6) });
        var drop = new Border { Background = R("DropZoneBg"), BorderBrush = R("DropZoneBorder"), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10), Padding = new Thickness(12), Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "Drop files here or click to add", HorizontalAlignment = HorizontalAlignment.Center, Foreground = R("TextPrimary") } };
        drop.MouseLeftButtonUp += async (_, _) => AddFiles(await AppServices.Dialogs.OpenAsync(this, "Choose files", true, FileFilter.Pdf, FileFilter.Images, FileFilter.Office, FileFilter.All));
        _runPanel.Children.Add(drop);
        if (_files.Count == 0 && _main.LastDocument?.Document.FilePath is { } cur)
        {
            var useCur = new Button { Content = $"Use “{Path.GetFileName(cur)}”", Style = (Style)Application.Current.FindResource("LinkButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            useCur.Click += (_, _) => AddFiles(new[] { cur });
            _runPanel.Children.Add(useCur);
        }
        for (int i = 0; i < _files.Count; i++)
        {
            var f = _files[i]; int idx = i;
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var rm = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Padding = new Thickness(6, 2, 6, 2), MinHeight = 0, FontSize = 10, ToolTip = "Remove" };
            rm.Click += (_, _) => { _files.RemoveAt(idx); RenderRun(); };
            DockPanel.SetDock(rm, Dock.Right);
            row.Children.Add(rm);
            row.Children.Add(new TextBlock { Text = $"{idx + 1}. {Path.GetFileName(f)}" + (_passwords.ContainsKey(f) ? "  🔒" : ""), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
            _runPanel.Children.Add(row);
        }
        var save = _wf?.Steps.LastOrDefault(s => s.Type == "save" && s.Enabled);
        bool fixedFolder = save != null && save.Get("folder").Length > 0;
        _runPanel.Children.Add(new TextBlock { Text = "SAVE RESULTS TO", Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 14, 0, 6) });
        if (fixedFolder) _runPanel.Children.Add(Ui.Text(save!.Get("folder") + " (set in the Save step)", 12.5));
        else
        {
            var fr = new DockPanel();
            var ch = new Button { Content = "Change…", Margin = new Thickness(8, 0, 0, 0) };
            ch.Click += async (_, _) => { var p = await AppServices.Dialogs.PickFolderAsync(this, "Save results to", _folder); if (p != null) { _folder = p; RenderRun(); } };
            DockPanel.SetDock(ch, Dock.Right);
            fr.Children.Add(ch);
            fr.Children.Add(new TextBlock { Text = _folder ?? "Choose when running", TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextPrimary") });
            _runPanel.Children.Add(fr);
        }
        _runPanel.Children.Add(Ui.Text("Originals are never changed. Results are written only if every step succeeds, and never overwrite existing files.", 11.5, secondary: true));
        var run = Ui.Btn(_task?.IsActive == true ? "Running…" : "Run workflow", true, true);
        run.IsEnabled = _task?.IsActive != true && _wf != null && _wf.Steps.Any(s => s.Enabled);
        run.HorizontalAlignment = HorizontalAlignment.Stretch; run.Margin = new Thickness(0, 14, 0, 0); run.Padding = new Thickness(16, 9, 16, 9);
        run.Click += async (_, _) => await RunAsync();
        _runPanel.Children.Add(run);
        if (_task?.IsActive == true)
        {
            var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            cancel.Click += (_, _) => _task?.Cancel();
            _runPanel.Children.Add(cancel);
        }
        if (result != null) RenderResult(result);
    }

    private readonly Dictionary<int, (TextBlock mark, TextBlock text)> _stepRows = new();
    private ProgressBar? _bar;

    private async Task RunAsync()
    {
        if (_wf == null) return;
        if (_files.Count == 0) { AddFiles(await AppServices.Dialogs.OpenAsync(this, "Choose files", true, FileFilter.Pdf, FileFilter.Images, FileFilter.Office, FileFilter.All)); if (_files.Count == 0) return; }
        var save = _wf.Steps.LastOrDefault(s => s.Type == "save" && s.Enabled);
        if ((save == null || save.Get("folder").Length == 0) && _folder == null)
        {
            _folder = await AppServices.Dialogs.PickFolderAsync(this, "Save results to");
            if (_folder == null) return;
        }
        var wf = _wf;
        var files = _files.ToList();
        RenderRun();
        // Live step list.
        _stepRows.Clear();
        var steps = wf.Steps.Where(s => s.Enabled).ToList();
        if (!steps.Any(s => s.Type == "save")) steps.Add(new WorkflowStep("save"));
        _runPanel.Children.Add(new TextBlock { Text = "PROGRESS", Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 16, 0, 6) });
        _bar = new ProgressBar { Height = 6, Maximum = 1 };
        _runPanel.Children.Add(_bar);
        for (int i = 0; i < steps.Count; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var mark = new TextBlock { Text = "○", Width = 22, Foreground = R("TextTertiary") };
            var text = new TextBlock { Text = WorkflowSteps.Find(steps[i].Type)?.Title ?? steps[i].Type, TextWrapping = TextWrapping.Wrap, Foreground = R("TextPrimary") };
            row.Children.Add(mark); row.Children.Add(text);
            _runPanel.Children.Add(row);
            _stepRows[i] = (mark, text);
        }
        WorkflowRunResult? result = null;
        var done = new TaskCompletionSource();
        bool needsOcr = steps.Any(s => WorkflowSteps.Find(s.Type)?.NeedsOcr == true);
        _task = AppServices.Tasks.Run($"Workflow — {wf.Name}", "workflow", async t =>
        {
            var progress = new Progress<WorkflowProgress>(p => Dispatcher.BeginInvoke(() =>
            {
                if (_bar != null) _bar.Value = (p.StepIndex + p.Fraction) / Math.Max(1, p.StepCount);
                foreach (var (i, (mark, _)) in _stepRows) if (i < p.StepIndex && mark.Text == "◐") { mark.Text = "✓"; mark.Foreground = R("Success"); }
                if (_stepRows.TryGetValue(p.StepIndex, out var row)) { row.mark.Text = "◐"; row.mark.Foreground = R("Accent"); row.text.Text = p.Message; }
                t.Report((p.StepIndex + p.Fraction) / Math.Max(1, p.StepCount), p.Message);
            }));
            result = await WorkflowRunner.RunAsync(wf, files, new WorkflowContext
            {
                Ocr = needsOcr ? AppServices.Ocr : null, OcrLanguage = AppServices.Settings.OcrLanguage, Progress = progress, Token = t.Token,
                DefaultOutputFolder = _folder, Passwords = new Dictionary<string, string>(_passwords),
            });
            foreach (var o in result.Outputs) await Dispatcher.InvokeAsync(() => t.Outputs.Add(o));
            await AppServices.Finder.NotifyExportedAsync(result.Outputs);
            if (result.Cancelled) throw new OperationCanceledException();
            if (!result.Succeeded) throw new InvalidOperationException(result.Error ?? "A step failed.");
        });
        void OnFinished(BackgroundTask t) { if (t == _task) done.TrySetResult(); }
        AppServices.Tasks.TaskFinished += OnFinished;
        RenderRunKeepProgress();
        await done.Task;
        AppServices.Tasks.TaskFinished -= OnFinished;
        RenderRun(result);
    }

    /// <summary>Refresh the Run button (now "Running…") without losing the live step list.</summary>
    private void RenderRunKeepProgress()
    {
        foreach (var b in _runPanel.Children.OfType<Button>()) if (b.Content as string == "Run workflow") { b.Content = "Running…"; b.IsEnabled = false; }
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        cancel.Click += (_, _) => _task?.Cancel();
        _runPanel.Children.Add(cancel);
    }

    private void RenderResult(WorkflowRunResult r)
    {
        _runPanel.Children.Add(new TextBlock { Text = "RESULT", Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 16, 0, 6) });
        foreach (var s in r.Steps)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var (mark, brush) = s.Status switch
            {
                StepStatus.Done => ("✓", R("Success")), StepStatus.Skipped => ("–", R("TextTertiary")), StepStatus.Failed => ("✕", R("Danger")),
                StepStatus.Cancelled => ("■", R("TextTertiary")), _ => ("○", R("TextTertiary")),
            };
            row.Children.Add(new TextBlock { Text = mark, Width = 22, Foreground = brush, FontWeight = FontWeights.Bold });
            var t = new StackPanel();
            t.Children.Add(new TextBlock { Text = $"{s.Title}" + (s.Duration.TotalMilliseconds > 0 ? $"  ·  {s.Duration.TotalSeconds:0.0} s" : ""), Foreground = R("TextPrimary") });
            if (s.Message.Length > 0) t.Children.Add(new TextBlock { Text = s.Message, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = s.Status == StepStatus.Failed ? R("Danger") : R("TextSecondary") });
            row.Children.Add(t);
            _runPanel.Children.Add(row);
        }
        if (!r.Succeeded)
        {
            _runPanel.Children.Add(new TextBlock { Text = r.Cancelled ? "Cancelled — nothing was saved." : "The workflow stopped — nothing was saved. Fix the step above and run again.", TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 8, 0, 0) });
            return;
        }
        foreach (var o in r.Outputs)
        {
            var path = o;
            var row = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 8, 0, 0) };
            var dp = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            void Act(string text, Action a) { var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("LinkButton"), FontSize = 12.5, Margin = new Thickness(10, 0, 0, 0) }; b.Click += (_, _) => a(); actions.Children.Add(b); }
            Act("Open", () => { if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _ = _main.OpenFilesAsync(new[] { path }); else try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { } });
            Act("Show in " + AppServices.Finder.Label, () => _ = AppServices.Finder.RevealAsync(path));
            DockPanel.SetDock(actions, Dock.Right);
            dp.Children.Add(actions);
            dp.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), FontWeight = FontWeights.SemiBold });
            row.Child = dp;
            _runPanel.Children.Add(row);
        }
    }
}
