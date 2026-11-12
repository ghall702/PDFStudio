using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using PdfStudio.Controls;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Tools;
using PdfStudio.Dialogs;
using PdfStudio.Services;

namespace PdfStudio;

/// <summary>Extract Embedded Images: previews of the actual image resources, filters, select, export.</summary>
public static class ExtractImagesWindow
{
    public static void Show(Window owner, PdfDocument doc)
    {
        var w = Ui.MakeWindow("Extract Embedded Images", 900, owner, resizable: true);
        w.SizeToContent = SizeToContent.Manual;
        w.Width = Math.Min(900, SystemParameters.WorkArea.Width - 40); w.Height = Math.Min(680, SystemParameters.WorkArea.Height - 40);
        var root = new DockPanel { Margin = new Thickness(20) };
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var minSize = new ComboBox { ItemsSource = new[] { "Any size", "≥ 64 px", "≥ 200 px", "≥ 500 px" }, SelectedIndex = 1, Width = 110, Margin = new Thickness(0, 0, 12, 0) };
        var dedupe = new CheckBox { Content = "Skip duplicates", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var pages = new ComboBox { ItemsSource = new[] { "All pages", "Current view's pages…" }, SelectedIndex = 0, Width = 150, Margin = new Thickness(0, 0, 12, 0) };
        var selectAll = new Button { Content = "Select all", Margin = new Thickness(0, 0, 8, 0) };
        var status = Ui.Text("Scanning…", 12, secondary: true);
        status.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(new TextBlock { Text = "Minimum size ", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource("TextPrimary") });
        top.Children.Add(minSize); top.Children.Add(dedupe); top.Children.Add(pages); top.Children.Add(selectAll); top.Children.Add(status);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var close = Ui.Btn("Close", isCancel: true); close.Click += (_, _) => w.Close();
        var toZip = Ui.Btn("Export as ZIP…");
        var toFolder = Ui.Btn("Export to folder…", true);
        bottom.Children.Add(close); bottom.Children.Add(toZip); bottom.Children.Add(toFolder);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        var grid = new WrapPanel();
        root.Children.Add(new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        w.Content = root;

        var items = new List<(EmbeddedImageInfo info, CheckBox check)>();
        CancellationTokenSource? cts = null;
        async void Scan()
        {
            cts?.Cancel(); cts = new CancellationTokenSource(); var ct = cts.Token;
            grid.Children.Clear(); items.Clear();
            int min = minSize.SelectedIndex switch { 0 => 1, 2 => 200, 3 => 500, _ => 64 };
            status.Text = "Scanning…";
            List<EmbeddedImageInfo> found;
            try { found = await Task.Run(() => EmbeddedImageExtractor.Scan(doc, Enumerable.Range(0, doc.PageCount), min, min, dedupe.IsChecked == true, new Progress<ExportProgress>(p => status.Text = $"Scanning page {p.Done} of {p.Total}…"), ct)); }
            catch (OperationCanceledException) { return; }
            status.Text = $"{found.Count} image(s)";
            foreach (var info in found)
            {
                var img = new Image { Width = 150, Height = 120, Stretch = Stretch.Uniform };
                var check = new CheckBox { IsChecked = true, Content = new TextBlock { Text = info.Description + (info.Occurrences > 1 ? $" ×{info.Occurrences}" : ""), TextWrapping = TextWrapping.Wrap, Width = 140, FontSize = 11 } };
                var sp = new StackPanel { Width = 170, Margin = new Thickness(0, 0, 10, 12) };
                var frame = new Border { Background = (Brush)Application.Current.FindResource("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Child = img };
                var save = new Button { Content = "Save…", Style = (Style)Application.Current.FindResource("LinkButton"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left };
                var inf = info;
                save.Click += async (_, _) =>
                {
                    var (data, ext) = EmbeddedImageExtractor.Extract(doc, inf.Ref);
                    var p = await AppServices.Dialogs.SaveAsync(w, "Save image", $"{doc.DisplayName} - page {inf.Ref.PageIndex + 1}{ext}", null, new FileFilter(ext.TrimStart('.').ToUpperInvariant() + " image", ext.TrimStart('.')));
                    if (p != null) { await File.WriteAllBytesAsync(p, data); await AppServices.Finder.NotifyExportedAsync(new[] { p }); }
                };
                sp.Children.Add(frame); sp.Children.Add(check); sp.Children.Add(save);
                grid.Children.Add(sp);
                items.Add((info, check));
                _ = Task.Run(() => EmbeddedImageExtractor.Thumbnail(doc, inf.Ref)).ContinueWith(t => { if (t.IsCompletedSuccessfully) w.Dispatcher.Invoke(() => img.Source = WpfBitmaps.FromEncoded(t.Result)); });
            }
        }
        minSize.SelectionChanged += (_, _) => Scan();
        dedupe.Click += (_, _) => Scan();
        selectAll.Click += (_, _) => { bool any = items.Any(i => i.check.IsChecked != true); foreach (var i in items) i.check.IsChecked = any; };
        async Task Export(bool zip)
        {
            var chosen = items.Where(i => i.check.IsChecked == true).Select(i => i.info).ToList();
            if (chosen.Count == 0) return;
            string? dest = zip ? await AppServices.Dialogs.SaveAsync(w, "Save ZIP", doc.DisplayName + " images.zip", null, FileFilter.Zip) : await AppServices.Dialogs.PickFolderAsync(w, "Export images to");
            if (dest == null) return;
            w.Close();
            AppServices.Tasks.Run($"Extract {chosen.Count} images", "images", async t =>
            {
                var outs = await Task.Run(() => EmbeddedImageExtractor.ExportAll(doc, chosen, dest, zip, new Progress<ExportProgress>(p => t.Report((double)p.Done / p.Total, p.CurrentFile ?? "")), t.Token));
                await Application.Current.Dispatcher.InvokeAsync(() => t.Outputs.Add(zip ? dest : outs.FirstOrDefault() ?? dest));
                await AppServices.Finder.NotifyExportedAsync(zip ? new[] { dest } : outs);
            });
        }
        toZip.Click += async (_, _) => await Export(true);
        toFolder.Click += async (_, _) => await Export(false);
        w.Loaded += (_, _) => Scan();
        w.Closed += (_, _) => cts?.Cancel();
        w.Show();
    }
}

/// <summary>Side-by-side comparison with synchronised scrolling and a per-page word diff.</summary>
public static class CompareWindow
{
    public static void Show(Window owner, PdfDocument a, PdfDocument b, bool ownsA, bool diff = true)
    {
        var w = new Window
        {
            Title = $"Compare — {a.DisplayName} ↔ {b.DisplayName}", Owner = owner, Width = Math.Min(1400, SystemParameters.WorkArea.Width - 40), Height = Math.Min(900, SystemParameters.WorkArea.Height - 40),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)Application.Current.FindResource("PanelBg"), FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
        };
        AppServices.Hub.Register(b); if (ownsA) AppServices.Hub.Register(a);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        var va = new PdfView { Hub = AppServices.Hub, Background = (Brush)Application.Current.FindResource("ViewerBg") };
        var vb = new PdfView { Hub = AppServices.Hub, Background = (Brush)Application.Current.FindResource("ViewerBg") };
        Grid.SetColumn(vb, 2);
        grid.Children.Add(va); grid.Children.Add(vb);
        grid.Children.Add(new Border { Background = (Brush)Application.Current.FindResource("Separator") }.Also(x => Grid.SetColumn(x, 1)));
        var list = new StackPanel { Margin = new Thickness(14) };
        var side = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(side, 3);
        grid.Children.Add(side);
        w.Content = grid;
        bool syncing = false;
        va.ViewChanged += (_, _) => { if (syncing) return; syncing = true; vb.SetOffset(va.OffsetX, va.OffsetY * (vb.Layout?.ExtentHeight ?? 1) / Math.Max(1, va.Layout?.ExtentHeight ?? 1)); syncing = false; };
        vb.ViewChanged += (_, _) => { if (syncing) return; syncing = true; va.SetOffset(vb.OffsetX, vb.OffsetY * (va.Layout?.ExtentHeight ?? 1) / Math.Max(1, vb.Layout?.ExtentHeight ?? 1)); syncing = false; };
        w.Loaded += async (_, _) =>
        {
            va.Document = a; vb.Document = b;
            if (!diff)
            {
                // Translation review: synchronised side-by-side reading, no word diff (the languages differ).
                w.Title = $"Original ↔ Translation — {a.DisplayName}";
                list.Children.Add(Ui.Text("Side by side", 15, true));
                list.Children.Add(Ui.Text("Scrolling is synchronised: the original is on the left, the translation on the right.", 12.5, secondary: true));
                return;
            }
            list.Children.Add(Ui.Text("Differences", 15, true));
            var status = Ui.Text("Comparing…", 12, secondary: true);
            list.Children.Add(status);
            var results = await Task.Run(() => PdfCompare.Compare(a, b));
            status.Text = $"{results.Count(r => r.Changes > 0 || r.VisualDifference > 0.01)} page(s) differ";
            var export = new Button { Content = "Export comparison report…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
            export.Click += async (_, _) =>
            {
                var path = await AppServices.Dialogs.SaveAsync(w, "Save comparison report", $"Comparison - {a.DisplayName} vs {b.DisplayName}.docx", a.FilePath != null ? System.IO.Path.GetDirectoryName(a.FilePath) : null,
                    FileFilter.Word, new FileFilter("Markdown", "md"), FileFilter.Text);
                if (path == null) return;
                try { PdfCompare.WriteReport(results, a.DisplayName, b.DisplayName, path); await AppServices.Finder.NotifyExportedAsync(new[] { path }); MainWindow.Instance?.ShowToast("Comparison report saved"); }
                catch (Exception ex) { Ui.Error("Report", ex); }
            };
            list.Children.Add(export);
            foreach (var r in results)
            {
                if (r.Changes == 0 && r.VisualDifference < 0.01) continue;
                var p = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 4), Foreground = (Brush)Application.Current.FindResource("TextPrimary") };
                foreach (var t in r.Tokens.Where(t => t.Kind != DiffKind.Same).Take(40))
                    p.Inlines.Add(new Run(t.Text + " ") { Background = t.Kind == DiffKind.Inserted ? new SolidColorBrush(Color.FromArgb(70, 52, 199, 89)) : new SolidColorBrush(Color.FromArgb(70, 229, 56, 59)), TextDecorations = t.Kind == DiffKind.Deleted ? TextDecorations.Strikethrough : null });
                var head = new Button { Content = $"Page {Math.Max(r.PageA, r.PageB) + 1}  ·  {r.Changes} text change(s){(r.VisualDifference > 0.01 ? $" · visual {r.VisualDifference:P0}" : "")}", Style = (Style)Application.Current.FindResource("LinkButton"), FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
                int page = Math.Max(0, r.PageA);
                head.Click += (_, _) => va.ScrollToPage(page);
                list.Children.Add(head); list.Children.Add(p);
            }
        };
        w.Closed += (_, _) => { va.Document = null; vb.Document = null; AppServices.Hub.Unregister(b); b.Dispose(); if (ownsA) { AppServices.Hub.Unregister(a); a.Dispose(); } };
        w.Show();
    }


}

/// <summary>Compare PDF from i ♡ tools: two dropped files, or the open document plus one more.</summary>
public static class CompareLauncher
{
    public static async Task LaunchAsync(ToolLaunch l)
    {
        var pdfs = l.Files.Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
        var main = l.Main;
        PdfDocument? a = null; bool ownsA = true;
        string? pathB = null;
        if (pdfs.Count >= 2) { a = await main.OpenWithPasswordAsync(pdfs[0]); pathB = pdfs[1]; }
        else
        {
            if (pdfs.Count == 1) a = await main.OpenWithPasswordAsync(pdfs[0]);
            else if (l.Current?.Document is { IsDisposed: false } cur) { a = cur; ownsA = false; }
            else
            {
                var fa = await AppServices.Dialogs.OpenAsync(main, "Choose the first PDF", false, FileFilter.Pdf);
                if (fa.Length == 0) return;
                a = await main.OpenWithPasswordAsync(fa[0]);
            }
            if (a == null) return;
            var fb = await AppServices.Dialogs.OpenAsync(main, $"Choose the PDF to compare with “{a.DisplayName}”", false, FileFilter.Pdf);
            if (fb.Length == 0) { if (ownsA) a.Dispose(); return; }
            pathB = fb[0];
        }
        if (a == null) return;
        var b = await main.OpenWithPasswordAsync(pathB!);
        if (b == null) { if (ownsA) a.Dispose(); return; }
        CompareWindow.Show(main, a, b, ownsA);
    }
}
