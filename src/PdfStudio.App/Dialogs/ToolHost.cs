using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Services;
using PdfStudio.Services;
using PdfStudio.Views;

namespace PdfStudio.Dialogs;

/// <summary>An input file in a tool window (with lazily created thumbnail and, for PDFs, page count and password).</summary>
public sealed class JobFile : Infrastructure.ObservableObject
{
    public required string Path { get; init; }
    public string? Password { get; set; }
    public string Name => System.IO.Path.GetFileName(Path);
    public long Size => File.Exists(Path) ? new FileInfo(Path).Length : 0;
    private int _pages;
    public int Pages { get => _pages; set { _pages = value; OnPropertyChanged(nameof(Pages)); OnPropertyChanged(nameof(Detail)); } }
    private ImageSource? _thumb;
    public ImageSource? Thumb { get => _thumb; set { _thumb = value; OnPropertyChanged(nameof(Thumb)); } }
    /// <summary>Per-file page range (Merge).</summary>
    public string Range { get; set; } = "";
    public string Detail => $"{ToolHost.FormatSize(Size)}{(Pages > 0 ? $" · {Pages} page{(Pages == 1 ? "" : "s")}" : "")}";
    public bool IsPdf => Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What a running tool sees.</summary>
public sealed class JobRun
{
    public required IReadOnlyList<JobFile> Files { get; init; }
    public required OptionsPanel O { get; init; }
    public required string OutputFolder { get; init; }
    public string? Url { get; init; }
    public BackgroundTask? Task { get; init; }
    public CancellationToken Token { get; init; }
    public void Report(double fraction, string message) => Task?.Report(Math.Clamp(fraction, 0, 1), message);
    /// <summary>A path in the output folder named after the source; never overwrites anything.</summary>
    public string Out(string source, string suffix, string extension)
        => Core.Tools.OutputNames.Unique(System.IO.Path.Combine(OutputFolder, System.IO.Path.GetFileNameWithoutExtension(source) + suffix + extension));
}

public sealed class JobOutcome
{
    public List<string> Outputs { get; } = new();
    public string? Summary { get; set; }
}

/// <summary>A tool's interface: inputs, options, preview and the work itself.</summary>
public sealed class SuiteJob
{
    public required string Id { get; init; }
    public SuiteInput Inputs { get; init; } = SuiteInput.Pdf;
    public bool Multiple { get; init; }
    /// <summary>Show per-file page ranges and drag reordering (Merge).</summary>
    public bool Ordered { get; init; }
    public bool PerFileRanges { get; init; }
    /// <summary>The tool can also take a web address instead of a file (HTML to PDF).</summary>
    public bool AcceptsUrl { get; init; }
    public string ProcessLabel { get; init; } = "Process";
    public Action<OptionsPanel, IReadOnlyList<JobFile>>? Options { get; init; }
    public required Func<JobRun, Task<JobOutcome>> Run { get; init; }
    /// <summary>Renders the first page with the options applied (PNG), for tools that change appearance.</summary>
    public Func<JobRun, Task<byte[]?>>? Preview { get; init; }
    /// <summary>Optional live information computed from the inputs (e.g. compression estimates).</summary>
    public Func<JobRun, Task<string?>>? Estimate { get; init; }
}

/// <summary>
/// The shared window used by every file-based tool in i ♡ tools: header, files (drag-and-drop, reorder, thumbnails),
/// options, preview, Process with progress and Cancel, then results with Open / Show in folder / Save as.
/// The open document is offered as input automatically. Work runs as a background task at below-normal priority.
/// </summary>
public sealed class ToolHost : Window
{
    public static void Open(ToolLaunch launch, string id) => Create(launch, id).Show();

    public static ToolHost Create(ToolLaunch launch, string id)
    {
        var tool = ToolSuite.Find(id) ?? throw new ArgumentException(id);
        return new ToolHost(launch, tool, SuiteJobs.Get(id));
    }

    private readonly ToolLaunch _launch;
    private readonly SuiteTool _tool;
    private readonly SuiteJob _job;
    private readonly ObservableCollection<JobFile> _files = new();
    private readonly OptionsPanel _options = new();
    private readonly StackPanel _filesPanel = new();
    private readonly Image _preview = new() { Stretch = Stretch.Uniform, MaxHeight = 420 };
    private readonly Border _previewBox;
    private readonly TextBlock _estimate = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox? _url;
    private readonly TextBlock _folderText = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _process;
    private readonly StackPanel _progressPanel = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 14, 0, 0) };
    private readonly ProgressBar _bar = new() { Height = 6, Minimum = 0, Maximum = 1 };
    private readonly TextBlock _status = new() { FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _results = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly Grid _body = new();
    private readonly FrameworkElement _left, _right;
    private string? _folder;
    private BackgroundTask? _task;
    private CancellationTokenSource? _previewCts;
    private static readonly SemaphoreSlim ThumbGate = new(1);

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    private ToolHost(ToolLaunch launch, SuiteTool tool, SuiteJob job)
    {
        _launch = launch; _tool = tool; _job = job;
        Owner = launch.Main;
        Title = tool.Title + " — i ♡ tools";
        Background = R("PanelBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        UseLayoutRounding = true;
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(1040, wa.Width - 40); Height = Math.Min(760, wa.Height - 40);
        MinWidth = 420; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AllowDrop = true;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark);

        var root = new DockPanel();
        // Header
        var head = new DockPanel { Margin = new Thickness(24, 18, 24, 10) };
        var icon = Dashboard.ToolIcon(tool, 44);
        icon.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var badge = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(9, 2, 9, 3), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10, 4, 0, 0),
            Background = new SolidColorBrush(tool.Ai ? Color.FromArgb(40, 124, 77, 255) : Color.FromArgb(36, 46, 176, 122)),
            Child = new TextBlock { Text = tool.Ai ? "AI · uses your OpenAI key" : "Offline · runs on this PC", FontSize = 11.5, Foreground = new SolidColorBrush(tool.Ai ? Color.FromRgb(124, 77, 255) : Color.FromRgb(30, 140, 95)) } };
        DockPanel.SetDock(badge, Dock.Right);
        head.Children.Add(badge);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = tool.Title, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
        titles.Children.Add(new TextBlock { Text = tool.Description, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 2, 0, 0) });
        head.Children.Add(titles);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        // Left: files (+ preview)
        var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(Section(job.Inputs == SuiteInput.Html && !job.Multiple ? "Source" : job.Multiple ? "Files" : "File"));
        if (job.AcceptsUrl)
        {
            _url = new TextBox { Margin = new Thickness(0, 0, 0, 8), ToolTip = "https://… — or add a local HTML file below" };
            left.Children.Add(Ui.Text("Web address", 12, secondary: true));
            left.Children.Add(_url);
        }
        var drop = new Border
        {
            Background = R("DropZoneBg"), BorderBrush = R("DropZoneBorder"), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 10), Cursor = Cursors.Hand,
        };
        var dropText = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        dropText.Children.Add(new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, Foreground = R("Accent") });
        dropText.Children.Add(new TextBlock { Text = $"Drop {InputNoun()} here or click to choose", HorizontalAlignment = HorizontalAlignment.Center, Foreground = R("TextPrimary"), Margin = new Thickness(0, 4, 0, 0) });
        drop.Child = dropText;
        drop.MouseLeftButtonUp += async (_, _) => await AddFilesAsync();
        left.Children.Add(drop);
        left.Children.Add(_filesPanel);
        _previewBox = new Border { CornerRadius = new CornerRadius(8), Background = R("ViewerBg"), Padding = new Thickness(10), Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed, Child = _preview };
        if (job.Preview != null)
        {
            left.Children.Add(Section("Preview"));
            left.Children.Add(_previewBox);
        }
        _left = new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(24, 0, 0, 16) };

        // Right: options, output, process, progress, results
        var right = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        right.Children.Add(Section("Options"));
        right.Children.Add(_options);
        _estimate.Foreground = R("TextSecondary");
        right.Children.Add(_estimate);
        right.Children.Add(Section("Save results to"));
        var folderRow = new DockPanel();
        var change = new Button { Content = "Change…", Margin = new Thickness(8, 0, 0, 0) };
        change.Click += async (_, _) => { var f = await AppServices.Dialogs.PickFolderAsync(this, "Save results to", _folder); if (f != null) { _folder = f; UpdateFolder(); } };
        DockPanel.SetDock(change, Dock.Right);
        folderRow.Children.Add(change);
        _folderText.Foreground = R("TextPrimary");
        folderRow.Children.Add(_folderText);
        right.Children.Add(folderRow);
        right.Children.Add(Ui.Text("Originals are never overwritten; new files get their own names.", 11.5, secondary: true));
        _process = Ui.Btn(job.ProcessLabel, true, true);
        _process.HorizontalAlignment = HorizontalAlignment.Stretch;
        _process.Margin = new Thickness(0, 16, 0, 0);
        _process.Padding = new Thickness(18, 9, 18, 9);
        _process.FontSize = 14;
        _process.Click += async (_, _) => await ProcessAsync();
        right.Children.Add(_process);
        _status.Foreground = R("TextSecondary");
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        cancel.Click += (_, _) => _task?.Cancel();
        _progressPanel.Children.Add(_bar); _progressPanel.Children.Add(_status); _progressPanel.Children.Add(cancel);
        right.Children.Add(_progressPanel);
        right.Children.Add(_results);
        _right = new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 24, 16) };

        _body.Children.Add(_left); _body.Children.Add(_right);
        root.Children.Add(_body);
        Content = root;
        SizeChanged += (_, _) => Relayout();
        Relayout();

        _options.Changed += () => { RefreshPreview(); RefreshEstimate(); };
        Drop += async (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f) { e.Handled = true; await AddPathsAsync(f); } };
        Closed += (_, _) => _previewCts?.Cancel();
        Loaded += async (_, _) =>
        {
            // Inputs: files dropped on the card, else the open document (when it's the right kind).
            var initial = launch.Files.ToList();
            if (initial.Count == 0 && launch.Current?.Document is { } doc && Accepts(".pdf"))
            {
                if (doc.FilePath != null && !doc.IsDirty) initial.Add(doc.FilePath);
                else if (doc.FilePath != null || doc.PageCount > 0) initial.Add(await System.Threading.Tasks.Task.Run(() => SnapshotOpenDocument(doc)));
            }
            await AddPathsAsync(initial);
            if (_files.Count == 0) BuildOptions();
        };
    }

    private string InputNoun() => _job.Inputs switch
    {
        SuiteInput.Image => _job.Multiple ? "images" : "an image",
        SuiteInput.Office => _job.Id switch { "word-to-pdf" => "Word documents", "ppt-to-pdf" => "presentations", "excel-to-pdf" => "workbooks", _ => "Office files" },
        SuiteInput.Html => "an HTML file",
        _ => _job.Multiple ? "PDFs" : "a PDF",
    };

    private static string SnapshotOpenDocument(PdfDocument doc)
    {
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-tools", PageSafe(doc.DisplayName) + ".pdf");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(tmp)!);
        doc.Save(tmp, new SaveOptions { BecomeDocumentPath = false });
        return tmp;
    }

    private static string PageSafe(string s) => string.Concat(s.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private TextBlock Section(string t) => new() { Text = t.ToUpperInvariant(), Style = (Style)Application.Current.FindResource("PanelSectionHeader"), Margin = new Thickness(0, 12, 0, 8) };

    private void Relayout()
    {
        bool narrow = ActualWidth > 0 && ActualWidth < 820;
        _body.ColumnDefinitions.Clear(); _body.RowDefinitions.Clear();
        if (narrow)
        {
            _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.2, GridUnitType.Star) });
            Grid.SetRow(_left, 0); Grid.SetColumn(_left, 0); Grid.SetRow(_right, 1); Grid.SetColumn(_right, 0);
            ((ScrollViewer)_right).Padding = new Thickness(24, 0, 24, 16);
            ((ScrollViewer)_left).Padding = new Thickness(24, 0, 24, 0);
        }
        else
        {
            _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 340 });
            Grid.SetRow(_left, 0); Grid.SetColumn(_left, 0); Grid.SetRow(_right, 0); Grid.SetColumn(_right, 1);
            ((ScrollViewer)_right).Padding = new Thickness(0, 0, 24, 16);
            ((ScrollViewer)_left).Padding = new Thickness(24, 0, 0, 16);
        }
    }

    // ------------------------------------------------------------------ inputs

    private bool Accepts(string ext)
    {
        ext = ext.ToLowerInvariant();
        return (_job.Inputs.HasFlag(SuiteInput.Pdf) && ext == ".pdf")
            || (_job.Inputs.HasFlag(SuiteInput.Image) && ToolRunner.IsImage(ext))
            || (_job.Inputs.HasFlag(SuiteInput.Html) && ext is ".html" or ".htm" or ".mht" or ".svg")
            || (_job.Inputs.HasFlag(SuiteInput.Office) && OfficeOk(ext));
    }

    private bool OfficeOk(string ext) => _job.Id switch
    {
        "word-to-pdf" => ext is ".doc" or ".docx" or ".rtf" or ".odt" or ".txt" or ".docm",
        "ppt-to-pdf" => ext is ".ppt" or ".pptx" or ".pptm" or ".odp",
        "excel-to-pdf" => ext is ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".csv",
        _ => ext is ".doc" or ".docx" or ".rtf" or ".odt" or ".xls" or ".xlsx" or ".csv" or ".ods" or ".ppt" or ".pptx" or ".odp",
    };

    private FileFilter[] Filters() => _job.Inputs switch
    {
        SuiteInput.Image => new[] { FileFilter.Images },
        SuiteInput.Html => new[] { new FileFilter("Web pages", "html", "htm", "mht", "svg") },
        SuiteInput.Office => new[] { _job.Id switch
        {
            "word-to-pdf" => new FileFilter("Word documents", "doc", "docx", "rtf", "odt", "txt"),
            "ppt-to-pdf" => new FileFilter("Presentations", "ppt", "pptx", "odp"),
            "excel-to-pdf" => new FileFilter("Spreadsheets", "xls", "xlsx", "csv", "ods"),
            _ => FileFilter.Office,
        } },
        _ => new[] { FileFilter.Pdf },
    };

    private async Task AddFilesAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(this, "Choose " + InputNoun(), _job.Multiple, Filters());
        await AddPathsAsync(files);
    }

    private async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var list = paths.Where(p => File.Exists(p) && Accepts(System.IO.Path.GetExtension(p))).ToList();
        var rejected = paths.Count() - list.Count;
        if (!_job.Multiple) { _files.Clear(); list = list.Take(1).ToList(); }
        foreach (var p in list)
        {
            if (_files.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase))) continue;
            var jf = new JobFile { Path = p };
            if (jf.IsPdf && Core.Tools.PdfSecurity.IsProtected(p) && _job.Id != "unlock")
            {
                // Ask now so every later step can open it.
                var pw = Ui.Password("Password required", $"“{jf.Name}” is password-protected. Enter its password to use it.");
                if (pw == null) continue;
                try { using var _ = PdfDocument.Open(p, pw); jf.Password = pw; }
                catch { Ui.Info("Wrong password", $"“{jf.Name}” couldn't be opened with that password."); continue; }
            }
            _files.Add(jf);
            _ = LoadThumbAsync(jf);
        }
        if (rejected > 0) ShowToast($"{rejected} file(s) skipped: {_tool.Title} takes {InputNoun()}.");
        if (_folder == null && _files.Count > 0) { _folder = DefaultFolder(_files[0].Path); UpdateFolder(); }
        if (_folder == null && _job.AcceptsUrl) { _folder = AppServices.Settings.LastToolOutputFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); UpdateFolder(); }
        RebuildFiles();
        BuildOptions();
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private static string DefaultFolder(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path)!;
        // Temporary snapshots of unsaved documents: suggest Documents instead.
        return dir.StartsWith(System.IO.Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
            ? AppServices.Settings.LastToolOutputFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) : dir;
    }

    private void UpdateFolder() => _folderText.Text = _folder ?? "—";

    private void ShowToast(string text) => _status.Text = text;

    private async Task LoadThumbAsync(JobFile f)
    {
        await ThumbGate.WaitAsync();
        try
        {
            if (f.IsPdf)
            {
                var (bmp, pages) = await System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        using var d = PdfDocument.Open(f.Path, f.Password);
                        var info = d.GetPage(0);
                        using var buf = d.RenderPage(0, 96 / Math.Max(info.Width, info.Height), Core.Documents.RenderOptions.Thumbnail, GatePriority.Background);
                        return (buf != null ? (BitmapSource?)FreezeCopy(WpfBitmaps.FromBuffer(buf)) : null, d.PageCount);
                    }
                    catch { return ((BitmapSource?)null, 0); }
                });
                f.Thumb = bmp; f.Pages = pages;
            }
            else if (ToolRunner.IsImage(System.IO.Path.GetExtension(f.Path)))
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 96; bi.UriSource = new Uri(f.Path); bi.EndInit(); bi.Freeze();
                f.Thumb = bi;
            }
            RebuildFiles();
            if (_files.IndexOf(f) == 0) { BuildOptions(); RefreshPreview(); RefreshEstimate(); }
        }
        catch { }
        finally { ThumbGate.Release(); }
    }

    private static BitmapSource FreezeCopy(BitmapSource b) { if (!b.IsFrozen) b.Freeze(); return b; }

    private void RebuildFiles()
    {
        _filesPanel.Children.Clear();
        for (int i = 0; i < _files.Count; i++)
        {
            var f = _files[i]; int idx = i;
            var row = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6), AllowDrop = _job.Ordered };
            var dp = new DockPanel();
            var thumb = new Border { Width = 54, Height = 64, Background = R("ViewerBg"), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 10, 0),
                Child = f.Thumb != null ? new Image { Source = f.Thumb, Stretch = Stretch.Uniform, Margin = new Thickness(3) } : new TextBlock { Text = Ext(f.Path), FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextSecondary") } };
            DockPanel.SetDock(thumb, Dock.Left);
            dp.Children.Add(thumb);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button Tool(string glyph, string tip, Action a) { var b = new Button { Content = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), ToolTip = tip, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, Margin = new Thickness(2, 0, 0, 0), FontSize = 11 }; b.Click += (_, _) => a(); tools.Children.Add(b); return b; }
            if (_job.Ordered && _files.Count > 1)
            {
                Tool("", "Move up", () => { if (idx > 0) { _files.Move(idx, idx - 1); RebuildFiles(); RefreshEstimate(); } });
                Tool("", "Move down", () => { if (idx < _files.Count - 1) { _files.Move(idx, idx + 1); RebuildFiles(); RefreshEstimate(); } });
            }
            Tool("", "Remove", () => { _files.RemoveAt(idx); RebuildFiles(); BuildOptions(); RefreshPreview(); RefreshEstimate(); });
            DockPanel.SetDock(tools, Dock.Right);
            dp.Children.Add(tools);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = (_job.Ordered ? $"{idx + 1}. " : "") + f.Name, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock { Text = f.Detail + (f.Password != null ? " · 🔒 unlocked for this session" : ""), FontSize = 11.5, Foreground = R("TextSecondary") });
            if (_job.PerFileRanges && f.IsPdf)
            {
                var range = new TextBox { Text = f.Range, Width = 150, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0), ToolTip = "Pages to include, e.g. 1-3, 7 (empty = all)" };
                range.TextChanged += (_, _) => f.Range = range.Text;
                var rr = new StackPanel { Orientation = Orientation.Horizontal };
                rr.Children.Add(new TextBlock { Text = "Pages ", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = R("TextSecondary"), Margin = new Thickness(0, 4, 4, 0) });
                rr.Children.Add(range);
                info.Children.Add(rr);
            }
            dp.Children.Add(info);
            row.Child = dp;
            if (_job.Ordered)
            {
                // Drag to reorder.
                row.MouseMove += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox) DragDrop.DoDragDrop(row, new DataObject("pdfstudio-jobfile", idx), DragDropEffects.Move); };
                row.Drop += (_, e) =>
                {
                    if (e.Data.GetData("pdfstudio-jobfile") is int from && from != idx) { e.Handled = true; _files.Move(from, idx); RebuildFiles(); RefreshEstimate(); }
                };
            }
            _filesPanel.Children.Add(row);
        }
        _process.IsEnabled = _files.Count > 0 || (_url != null);
    }

    private static string Ext(string p) => System.IO.Path.GetExtension(p).TrimStart('.').ToUpperInvariant();

    private void BuildOptions()
    {
        _options.Reset();
        _job.Options?.Invoke(_options, _files);
    }

    private JobRun MakeRun(BackgroundTask? t, CancellationToken ct) => new()
    {
        Files = _files.ToList(), O = _options, OutputFolder = _folder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Url = _url?.Text.Trim(), Task = t, Token = ct,
    };

    private void RefreshPreview()
    {
        if (_job.Preview == null || _files.Count == 0) { _previewBox.Visibility = Visibility.Collapsed; return; }
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();
        var run = MakeRun(null, cts.Token);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await System.Threading.Tasks.Task.Delay(250, cts.Token); // debounce while typing
            try
            {
                var png = await System.Threading.Tasks.Task.Run(() => _job.Preview(run), cts.Token);
                if (cts.IsCancellationRequested || png == null) return;
                _preview.Source = WpfBitmaps.FromEncoded(png);
                _previewBox.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _estimate.Text = "Preview unavailable: " + ex.Message; }
        });
    }

    private CancellationTokenSource? _estimateCts;
    private void RefreshEstimate()
    {
        if (_job.Estimate == null || _files.Count == 0) { _estimate.Text = ""; return; }
        _estimateCts?.Cancel();
        var cts = _estimateCts = new CancellationTokenSource();
        var run = MakeRun(null, cts.Token);
        _estimate.Text = "Estimating…";
        _ = System.Threading.Tasks.Task.Run(() => _job.Estimate(run), cts.Token).ContinueWith(t =>
        {
            if (!cts.IsCancellationRequested) Dispatcher.Invoke(() => _estimate.Text = t.IsCompletedSuccessfully ? t.Result ?? "" : "");
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ processing

    private async Task ProcessAsync()
    {
        if (_task?.IsActive == true) return;
        if (_files.Count == 0 && string.IsNullOrWhiteSpace(_url?.Text)) { await AddFilesAsync(); if (_files.Count == 0) return; }
        if (_folder == null) { _folder = await AppServices.Dialogs.PickFolderAsync(this, "Save results to"); if (_folder == null) return; UpdateFolder(); }
        Directory.CreateDirectory(_folder);
        AppServices.Settings.LastToolOutputFolder = _folder;
        _results.Children.Clear();
        _process.IsEnabled = false;
        _progressPanel.Visibility = Visibility.Visible;
        _bar.Value = 0; _status.Text = "Starting…";
        JobOutcome? outcome = null;
        var done = new TaskCompletionSource();
        _task = AppServices.Tasks.Run($"{_tool.Title}" + (_files.Count == 1 ? " — " + _files[0].Name : _files.Count > 1 ? $" — {_files.Count} files" : ""), _tool.Id, async t =>
        {
            outcome = await _job.Run(MakeRun(t, t.Token));
            foreach (var o in outcome.Outputs) await Dispatcher.InvokeAsync(() => t.Outputs.Add(o));
            await AppServices.Finder.NotifyExportedAsync(outcome.Outputs.Where(File.Exists));
        });
        void OnChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(() => { _bar.Value = _task.Progress; _status.Text = _task.Status; });
        _task.PropertyChanged += OnChanged;
        void OnFinished(BackgroundTask t) { if (t == _task) done.TrySetResult(); }
        AppServices.Tasks.TaskFinished += OnFinished;
        await done.Task;
        AppServices.Tasks.TaskFinished -= OnFinished;
        _task.PropertyChanged -= OnChanged;
        _process.IsEnabled = true;
        _progressPanel.Visibility = Visibility.Collapsed;
        ShowResults(_task, outcome);
    }

    private void ShowResults(BackgroundTask t, JobOutcome? outcome)
    {
        _results.Children.Clear();
        if (t.State == TaskState.Cancelled) { _results.Children.Add(Ui.Text("Cancelled. No files were written.", 13, secondary: true)); return; }
        if (t.State == TaskState.Failed)
        {
            _results.Children.Add(new TextBlock { Text = "Couldn't finish: " + t.Error, TextWrapping = TextWrapping.Wrap, Foreground = R("Danger"), FontSize = 13 });
            return;
        }
        _results.Children.Add(Section("Result"));
        if (!string.IsNullOrWhiteSpace(outcome?.Summary))
            _results.Children.Add(new TextBox { Text = outcome!.Summary, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = R("TextPrimary"), FontSize = 12.5, Margin = new Thickness(0, 0, 0, 10) });
        var outputs = outcome?.Outputs ?? new List<string>();
        foreach (var o in outputs)
        {
            var path = o;
            var row = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 0, 6) };
            var dp = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            void Act(string text, Action a) { var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("LinkButton"), FontSize = 12.5, Margin = new Thickness(10, 0, 0, 0) }; b.Click += (_, _) => a(); actions.Children.Add(b); }
            Act("Open", () => OpenResult(path));
            Act("Show in " + AppServices.Finder.Label, () => _ = AppServices.Finder.RevealAsync(path));
            Act("Save as…", async () =>
            {
                var target = await AppServices.Dialogs.SaveAsync(this, "Save a copy", System.IO.Path.GetFileName(path), System.IO.Path.GetDirectoryName(path), new FileFilter(Ext(path) + " file", Ext(path).ToLowerInvariant()));
                if (target != null && !target.Equals(path, StringComparison.OrdinalIgnoreCase)) File.Copy(path, target, true);
            });
            DockPanel.SetDock(actions, Dock.Right);
            dp.Children.Add(actions);
            var info = new StackPanel();
            info.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock { Text = FormatSize(File.Exists(path) ? new FileInfo(path).Length : 0), FontSize = 11.5, Foreground = R("TextSecondary") });
            dp.Children.Add(info);
            row.Child = dp;
            _results.Children.Add(row);
        }
        if (outputs.Count > 1)
        {
            var openFolder = new Button { Content = "Open folder", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            openFolder.Click += (_, _) => _ = AppServices.Finder.OpenFolderAsync(System.IO.Path.GetDirectoryName(outputs[0])!);
            _results.Children.Add(openFolder);
        }
    }

    private void OpenResult(string path)
    {
        if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) _ = _launch.Main.OpenFilesAsync(new[] { path });
        else try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { Ui.Error("Open", ex); }
    }

    public static string FormatSize(long b) => b >= 1 << 30 ? $"{b / 1073741824.0:0.##} GB" : b >= 1 << 20 ? $"{b / 1048576.0:0.#} MB" : b >= 1024 ? $"{b / 1024.0:0} KB" : $"{b} B";
}

/// <summary>Inline options form (the same controls as <see cref="FormDialog"/>, embedded in a tool window).</summary>
public sealed class OptionsPanel : StackPanel
{
    private readonly Dictionary<string, FrameworkElement> _controls = new();
    private readonly Dictionary<string, FrameworkElement> _rows = new();
    public event Action? Changed;
    private bool _building;

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    public void Reset() { Children.Clear(); _controls.Clear(); _rows.Clear(); }

    private void Raise() { if (!_building) Changed?.Invoke(); }

    private void Row(string key, string? label, FrameworkElement control, string? help)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (label != null) sp.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 5), Foreground = R("TextPrimary") });
        sp.Children.Add(control);
        if (help != null) sp.Children.Add(new TextBlock { Text = help, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), Margin = new Thickness(0, 4, 0, 0) });
        _rows[key] = sp;
        Children.Add(sp);
    }

    public OptionsPanel Note(string text) { Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Foreground = R("TextSecondary"), Margin = new Thickness(0, 0, 0, 12) }); return this; }

    public OptionsPanel Choice(string key, string label, IEnumerable<string> options, string? selected = null, string? help = null)
    {
        var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var o in options) cb.Items.Add(o);
        cb.SelectedItem = selected != null && cb.Items.Contains(selected) ? selected : cb.Items.Count > 0 ? cb.Items[0] : null;
        cb.SelectionChanged += (_, _) => Raise();
        _controls[key] = cb; Row(key, label, cb, help);
        return this;
    }

    /// <summary>Segmented choice with explanations (radio cards).</summary>
    public OptionsPanel Radio(string key, string label, IEnumerable<(string value, string text, string? detail)> options, string selected)
    {
        var sp = new StackPanel();
        var group = key + Guid.NewGuid().ToString("N")[..6];
        foreach (var (value, text, detail) in options)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
            if (detail != null) content.Children.Add(new TextBlock { Text = detail, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary") });
            var rb = new RadioButton { GroupName = group, Content = content, Tag = value, IsChecked = value == selected, Margin = new Thickness(0, 0, 0, 6) };
            rb.Checked += (_, _) => Raise();
            sp.Children.Add(rb);
        }
        _controls[key] = sp; Row(key, label, sp, null);
        return this;
    }

    public OptionsPanel Text(string key, string label, string value = "", string? help = null, bool multiline = false)
    {
        var tb = new TextBox { Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 60 : 0 };
        tb.TextChanged += (_, _) => Raise();
        _controls[key] = tb; Row(key, label, tb, help);
        return this;
    }

    public OptionsPanel Password(string key, string label, string? help = null)
    {
        var pb = new PasswordBox();
        pb.PasswordChanged += (_, _) => Raise();
        _controls[key] = pb; Row(key, label, pb, help);
        return this;
    }

    public OptionsPanel Number(string key, string label, double value, double min, double max, double step = 1, string? help = null)
    {
        var dp = new DockPanel();
        var tb = new TextBox { Text = value.ToString(System.Globalization.CultureInfo.CurrentCulture), Width = 70, Margin = new Thickness(10, 0, 0, 0) };
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, SmallChange = step, LargeChange = step * 5, IsSnapToTickEnabled = step >= 1, TickFrequency = step, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, _) => { tb.Text = Math.Round(slider.Value, step < 1 ? 2 : 0).ToString(System.Globalization.CultureInfo.CurrentCulture); };
        tb.TextChanged += (_, _) => { if (double.TryParse(tb.Text, out var v) && v >= min && v <= max && Math.Abs(v - slider.Value) > 1e-9) slider.Value = v; Raise(); };
        DockPanel.SetDock(tb, Dock.Right);
        dp.Children.Add(tb); dp.Children.Add(slider);
        _controls[key] = tb; Row(key, label, dp, help);
        return this;
    }

    public OptionsPanel Check(string key, string text, bool value, string? help = null)
    {
        var cb = new CheckBox { Content = text, IsChecked = value };
        cb.Click += (_, _) => Raise();
        _controls[key] = cb; Row(key, null, cb, help);
        return this;
    }

    public OptionsPanel Color(string key, string label, string hex)
    {
        var dp = new DockPanel();
        var swatch = new Border { Width = 28, Height = 22, CornerRadius = new CornerRadius(4), BorderBrush = R("Separator"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0) };
        var tb = new TextBox { Text = hex, Width = 90 };
        void Paint() { try { swatch.Background = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(tb.Text)); } catch { } }
        tb.TextChanged += (_, _) => { Paint(); Raise(); };
        Paint();
        var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
        foreach (var p in new[] { "#3C3C3C", "#C81E1E", "#1E5FC8", "#1E8E3E", "#7A7A7A" })
        {
            var b = new Button { Width = 20, Height = 20, Padding = new Thickness(0), MinHeight = 0, Margin = new Thickness(2, 0, 0, 0), Background = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(p)), ToolTip = p };
            var pp = p; b.Click += (_, _) => tb.Text = pp;
            presets.Children.Add(b);
        }
        DockPanel.SetDock(swatch, Dock.Left); dp.Children.Add(swatch);
        DockPanel.SetDock(tb, Dock.Left); dp.Children.Add(tb);
        dp.Children.Add(presets);
        _controls[key] = tb; Row(key, label, dp, null);
        return this;
    }

    public OptionsPanel File(string key, string label, FileFilter filter, string? help = null)
    {
        var dp = new DockPanel();
        var tb = new TextBox { IsReadOnly = true };
        var b = new Button { Content = "Choose…", Margin = new Thickness(8, 0, 0, 0) };
        b.Click += async (_, _) => { var f = await AppServices.Dialogs.OpenAsync(Window.GetWindow(this), label, false, filter); if (f.Length > 0) { tb.Text = f[0]; Raise(); } };
        DockPanel.SetDock(b, Dock.Right);
        dp.Children.Add(b); dp.Children.Add(tb);
        _controls[key] = tb; Row(key, label, dp, help);
        return this;
    }

    public string Str(string key) => _controls.TryGetValue(key, out var c) ? c switch
    {
        ComboBox cb => cb.SelectedItem?.ToString() ?? "",
        TextBox tb => tb.Text,
        PasswordBox pb => pb.Password,
        StackPanel sp => sp.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "",
        CheckBox ch => ch.IsChecked == true ? "true" : "false",
        _ => "",
    } : "";

    public bool Bool(string key) => Str(key) == "true";
    public double Num(string key, double fallback) => double.TryParse(Str(key), out var v) ? v : fallback;

    public void Show(string key, bool visible) { if (_rows.TryGetValue(key, out var r)) r.Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }
}
