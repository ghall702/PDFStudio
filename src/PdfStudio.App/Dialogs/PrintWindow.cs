using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Services;
using PdfStudio.Core.Tools;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using System.Windows.Controls.Primitives;
using PageRange = PdfStudio.Core.Tools.PageRange;
using RenderOptions = PdfStudio.Core.Documents.RenderOptions;

namespace PdfStudio;

/// <summary>Print dialog: every common option, the manufacturer's advanced settings, and a live sheet preview.</summary>
public static class PrintWindow
{
    public static void Show(Window? owner, PdfDocument doc, int currentPage, IReadOnlyList<int> selected)
    {
        LocalPrintServer server;
        List<PrintQueue> queues;
        try
        {
            server = new LocalPrintServer();
            queues = server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections }).OrderBy(q => q.FullName).ToList();
        }
        catch (Exception ex) { Ui.Message("Printing", "Couldn't list printers: " + ex.Message); return; }
        if (queues.Count == 0) { Ui.Info("Printing", "No printers are installed."); return; }
        var S = AppServices.Settings;
        int sheetIndex = 0;
        List<PrintSheet> sheets = new();
        var thumbCache = new Dictionary<int, BitmapSource>();

        var w = Ui.MakeWindow("Print", 980, owner, resizable: true);
        w.SizeToContent = SizeToContent.Manual;
        w.Width = Math.Min(980, SystemParameters.WorkArea.Width - 40);
        w.Height = Math.Min(720, SystemParameters.WorkArea.Height - 40);
        var root = new Grid { Margin = new Thickness(0) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        var form = new StackPanel { Margin = new Thickness(22, 18, 18, 18) };
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(scroll);
        w.SizeChanged += (_, e) => { bool narrow = e.NewSize.Width < 760; root.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star); root.ColumnDefinitions[0].Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(400); };

        T Add<T>(string label, T control) where T : FrameworkElement
        {
            form.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 10, 0, 4), Foreground = (Brush)Application.Current.FindResource("TextPrimary") });
            form.Children.Add(control);
            return control;
        }
        var printer = Add("Printer", new ComboBox { ItemsSource = queues.Select(q => q.FullName).ToList() });
        printer.SelectedItem = queues.FirstOrDefault(q => q.FullName == S.LastPrinter)?.FullName ?? (LocalPrintServer.GetDefaultPrintQueue()?.FullName is { } def && queues.Any(q => q.FullName == def) ? def : queues[0].FullName);
        var driverRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var driverBtn = new Button { Content = "Printer settings…", ToolTip = "Manufacturer's settings: trays, stapling, hole punching, finishing, secure print, quality" };
        var driverNote = new TextBlock { Foreground = (Brush)Application.Current.FindResource("TextSecondary"), FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(driverBtn, Dock.Left);
        driverRow.Children.Add(driverBtn); driverRow.Children.Add(driverNote);
        form.Children.Add(driverRow);

        var copiesRow = new StackPanel { Orientation = Orientation.Horizontal };
        var copies = new TextBox { Text = "1", Width = 60 };
        var collate = new CheckBox { Content = "Collate", IsChecked = true, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        copiesRow.Children.Add(copies); copiesRow.Children.Add(collate);
        Add("Copies", copiesRow);

        var pages = Add("Pages", new ComboBox { ItemsSource = new[] { "All pages", "Current page", $"Selected pages ({PageRange.Format(selected)})", "Custom range" }, SelectedIndex = 0 });
        var range = new TextBox { Text = PageRange.Format(selected), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
        form.Children.Add(range);
        var subset = Add("Include", new ComboBox { ItemsSource = new[] { "All pages in range", "Odd pages only", "Even pages only" }, SelectedIndex = 0 });
        var reverse = new CheckBox { Content = "Reverse order", Margin = new Thickness(0, 6, 0, 0) };
        form.Children.Add(reverse);

        var paper = Add("Paper size", new ComboBox());
        var orientation = Add("Orientation", new ComboBox { ItemsSource = new[] { "Automatic", "Portrait", "Landscape" }, SelectedIndex = 0 });
        var source = Add("Paper source", new ComboBox());
        var duplex = Add("Two-sided", new ComboBox());
        var color = Add("Colour", new ComboBox { ItemsSource = new[] { "Colour", "Greyscale" }, SelectedIndex = 0 });
        var layout = Add("Layout", new ComboBox { ItemsSource = new[] { "1 page per sheet", "2 pages per sheet", "4 pages per sheet", "6 pages per sheet", "9 pages per sheet", "16 pages per sheet", "Booklet (fold in half)" }, SelectedIndex = 0 });
        var scaling = Add("Scaling", new ComboBox { ItemsSource = new[] { "Fit to printable area", "Actual size", "Shrink oversized pages", "Custom" }, SelectedIndex = 0 });
        var custom = new TextBox { Text = "100", Width = 70, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0), ToolTip = "Percent" };
        form.Children.Add(custom);
        var annots = new CheckBox { Content = "Print comments and markup", IsChecked = S.PrintAnnotations, Margin = new Thickness(0, 12, 0, 0) };
        var asImage = new CheckBox { Content = "Print as image (for problem files or printers)", Margin = new Thickness(0, 6, 0, 0) };
        form.Children.Add(annots); form.Children.Add(asImage);

        // Preview
        var previewHost = new DockPanel { Background = (Brush)Application.Current.FindResource("ViewerBg") };
        Grid.SetColumn(previewHost, 1);
        root.Children.Add(previewHost);
        var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 14) };
        var prev = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Width = 36 };
        var next = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Width = 36 };
        var sheetLabel = new TextBlock { Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource("TextSecondary") };
        nav.Children.Add(prev); nav.Children.Add(sheetLabel); nav.Children.Add(next);
        DockPanel.SetDock(nav, Dock.Bottom);
        previewHost.Children.Add(nav);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 22, 18) };
        var cancel = Ui.Btn("Cancel", isCancel: true);
        var print = Ui.Btn("Print", true, true);
        buttons.Children.Add(cancel); buttons.Children.Add(print);
        DockPanel.SetDock(buttons, Dock.Bottom);
        previewHost.Children.Add(buttons);
        var sheetCanvas = new Grid { Margin = new Thickness(30) };
        previewHost.Children.Add(sheetCanvas);
        w.Content = root;

        PrintQueue Queue() => queues.First(q => q.FullName == (string)printer.SelectedItem);
        PrintCapabilities? caps = null;
        byte[]? driverDevMode = null;
        void LoadCaps()
        {
            driverDevMode = null; driverNote.Text = "";
            try { caps = Queue().GetPrintCapabilities(); } catch { caps = null; }
            var sizes = caps?.PageMediaSizeCapability?.Where(m => m.PageMediaSizeName.HasValue).Select(m => m.PageMediaSizeName!.Value.ToString()).Distinct().ToList() ?? new();
            if (sizes.Count == 0) sizes = new() { "ISOA4", "NorthAmericaLetter" };
            paper.ItemsSource = sizes.Prepend("Printer default").ToList();
            var def = Queue().UserPrintTicket?.PageMediaSize?.PageMediaSizeName?.ToString();
            paper.SelectedItem = def != null && sizes.Contains(def) ? def : "Printer default";
            source.ItemsSource = new[] { "Automatic" }.Concat(caps?.InputBinCapability?.Select(b => b.ToString()) ?? Enumerable.Empty<string>()).Distinct().ToList();
            source.SelectedIndex = 0;
            var dup = new List<string> { "One-sided" };
            if (caps?.DuplexingCapability?.Contains(Duplexing.TwoSidedLongEdge) == true) dup.Add("Two-sided (long edge)");
            if (caps?.DuplexingCapability?.Contains(Duplexing.TwoSidedShortEdge) == true) dup.Add("Two-sided (short edge)");
            duplex.ItemsSource = dup; duplex.SelectedIndex = 0;
            color.IsEnabled = caps?.OutputColorCapability?.Contains(OutputColor.Color) != false;
            foreach (var c in new Control[] { paper, orientation, source, duplex, color }) c.IsEnabled = true;
        }
        printer.SelectionChanged += (_, _) => { LoadCaps(); Refresh(); };
        LoadCaps();
        driverBtn.Click += (_, _) =>
        {
            var q = Queue();
            var dm = driverDevMode ?? PrintEngine.TicketToDevMode(q, BuildTicket(q));
            var result = PrintEngine.ShowDriverDialog(new WindowInteropHelper(w).Handle, q.FullName, dm);
            if (result == null) return;
            driverDevMode = result;
            // The driver's settings are authoritative now (they include private options such as finishing).
            foreach (var c in new Control[] { paper, orientation, source, duplex, color }) c.IsEnabled = false;
            driverNote.Text = "Using the printer's own settings for paper, tray, two-sided, colour and finishing.";
            Refresh();
        };

        PrintTicket BuildTicket(PrintQueue q)
        {
            var t = (q.UserPrintTicket ?? q.DefaultPrintTicket).Clone();
            if (paper.SelectedItem is string ps && ps != "Printer default" && Enum.TryParse<PageMediaSizeName>(ps, out var pn))
            {
                var cap = caps?.PageMediaSizeCapability?.FirstOrDefault(m => m.PageMediaSizeName == pn);
                t.PageMediaSize = cap != null && cap.Width.HasValue ? new PageMediaSize(pn, cap.Width.Value, cap.Height ?? cap.Width.Value) : new PageMediaSize(pn);
            }
            if (orientation.SelectedIndex == 1) t.PageOrientation = PageOrientation.Portrait;
            else if (orientation.SelectedIndex == 2) t.PageOrientation = PageOrientation.Landscape;
            else
            {
                var first = doc.GetPage(currentPage);
                bool land = layout.SelectedIndex is 1 or 6 ? first.Height > first.Width : first.Width > first.Height;
                t.PageOrientation = land ? PageOrientation.Landscape : PageOrientation.Portrait;
            }
            if (source.SelectedIndex > 0 && Enum.TryParse<InputBin>((string)source.SelectedItem, out var bin)) t.InputBin = bin;
            t.Duplexing = (duplex.SelectedItem as string) switch { "Two-sided (long edge)" => Duplexing.TwoSidedLongEdge, "Two-sided (short edge)" => Duplexing.TwoSidedShortEdge, _ => Duplexing.OneSided };
            if (layout.SelectedIndex == 6 && caps?.DuplexingCapability?.Contains(Duplexing.TwoSidedShortEdge) == true) t.Duplexing = Duplexing.TwoSidedShortEdge;
            t.OutputColor = color.SelectedIndex == 1 ? OutputColor.Grayscale : OutputColor.Color;
            t.CopyCount = 1; // copies are handled by PDF Studio (works with every driver)
            return q.MergeAndValidatePrintTicket(q.UserPrintTicket ?? q.DefaultPrintTicket, t).ValidatedPrintTicket;
        }

        PrintPlanOptions Plan()
        {
            string r = pages.SelectedIndex switch { 1 => (currentPage + 1).ToString(), 2 => PageRange.Format(selected), 3 => range.Text, _ => "" };
            return new PrintPlanOptions
            {
                Range = r, Subset = (PrintSubset)subset.SelectedIndex, Reverse = reverse.IsChecked == true, Booklet = layout.SelectedIndex == 6,
                PerSheet = layout.SelectedIndex switch { 1 => PagesPerSheet.Two, 2 => PagesPerSheet.Four, 3 => PagesPerSheet.Six, 4 => PagesPerSheet.Nine, 5 => PagesPerSheet.Sixteen, _ => PagesPerSheet.One },
            };
        }

        void Refresh()
        {
            range.Visibility = pages.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
            custom.Visibility = scaling.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
            try { sheets = PrintPlanner.Plan(doc.PageCount, Plan()); }
            catch (FormatException ex) { sheetLabel.Text = ex.Message; sheets = new(); }
            sheetIndex = Math.Clamp(sheetIndex, 0, Math.Max(0, sheets.Count - 1));
            DrawSheet();
        }
        void DrawSheet()
        {
            sheetCanvas.Children.Clear();
            if (sheets.Count == 0) return;
            sheetLabel.Text = $"Sheet {sheetIndex + 1} of {sheets.Count}";
            var sheet = sheets[sheetIndex];
            bool landscape;
            try { landscape = BuildTicket(Queue()).PageOrientation == PageOrientation.Landscape; } catch { landscape = false; }
            double aspect = landscape ? 1.414 : 1 / 1.414;
            var paperBox = new Viewbox { Stretch = Stretch.Uniform };
            var paperGrid = new Grid { Width = aspect >= 1 ? 600 : 600 * aspect, Height = aspect >= 1 ? 600 / aspect : 600, Background = Brushes.White };
            paperGrid.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.25 };
            int cols = sheet.Columns, rows = sheet.Rows;
            if (cols != rows && (cols > rows) != landscape) (cols, rows) = (rows, cols);
            for (int c = 0; c < cols; c++) paperGrid.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0; r < rows; r++) paperGrid.RowDefinitions.Add(new RowDefinition());
            for (int k = 0; k < sheet.Pages.Length; k++)
            {
                int p = sheet.Pages[k];
                var img = new Image { Margin = new Thickness(cols * rows > 1 ? 10 : 18), Stretch = Stretch.Uniform };
                if (p >= 0)
                {
                    if (thumbCache.TryGetValue(p, out var bmp)) img.Source = bmp;
                    else
                    {
                        int pp = p;
                        Task.Run(() => doc.RenderPage(pp, 90 / 72.0, color.SelectedIndex == 1 ? RenderOptions.Grayscale(RenderOptions.Thumbnail) : RenderOptions.Thumbnail, Core.Pdfium.GatePriority.Prefetch))
                            .ContinueWith(t => { if (t.Result != null) { var b = WpfBitmaps.FromBuffer(t.Result); w.Dispatcher.Invoke(() => { thumbCache[pp] = b; img.Source = b; }); } });
                    }
                }
                Grid.SetColumn(img, k % cols); Grid.SetRow(img, k / cols);
                paperGrid.Children.Add(img);
            }
            paperBox.Child = paperGrid;
            sheetCanvas.Children.Add(paperBox);
        }
        foreach (var c in new Selector[] { pages, subset, paper, orientation, layout, scaling, color }) c.SelectionChanged += (_, _) => Refresh();
        range.TextChanged += (_, _) => Refresh();
        reverse.Click += (_, _) => Refresh();
        prev.Click += (_, _) => { if (sheetIndex > 0) { sheetIndex--; DrawSheet(); } };
        next.Click += (_, _) => { if (sheetIndex < sheets.Count - 1) { sheetIndex++; DrawSheet(); } };
        cancel.Click += (_, _) => w.Close();
        print.Click += (_, _) =>
        {
            if (sheets.Count == 0) { Ui.Info("Print", "There are no pages to print with these settings."); return; }
            var q = Queue();
            byte[] devmode;
            try { devmode = driverDevMode ?? PrintEngine.TicketToDevMode(q, BuildTicket(q)); }
            catch (Exception ex) { Ui.Message("Printer settings", ex.Message); return; }
            int n = int.TryParse(copies.Text, out var cn) ? Math.Clamp(cn, 1, 999) : 1;
            var o = new PrintJobOptions
            {
                Printer = q.FullName, DevMode = devmode, Plan = Plan(), Scaling = (PrintScaling)scaling.SelectedIndex, CustomScalePercent = double.TryParse(custom.Text, out var pct) ? pct : 100,
                Grayscale = color.SelectedIndex == 1, Annotations = annots.IsChecked == true, AsImage = asImage.IsChecked == true, ImageDpi = S.PrintImageDpi,
                Copies = n, Collate = collate.IsChecked == true, ManualCopies = true, JobName = doc.DisplayName,
            };
            S.LastPrinter = q.FullName; S.PrintAnnotations = o.Annotations; S.Save();
            w.Close();
            AppServices.Tasks.Run("Print " + doc.DisplayName, "print", async t =>
            {
                await PrintEngine.PrintAsync(doc, o, new Progress<(int done, int total, string status)>(p => t.Report(p.total == 0 ? 0 : (double)p.done / p.total, p.status)), t.Token);
                t.Status = "Print job submitted";
            });
            MainWindow.Instance?.ShowToast("Preparing print job…");
        };
        Refresh();
        w.ShowDialog();
    }
}
