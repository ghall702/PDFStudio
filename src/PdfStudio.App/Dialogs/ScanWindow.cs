using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using PdfStudio.Core.Workflows;
using PdfStudio.Services;
using PdfStudio.Views;
using SkiaSharp;

namespace PdfStudio.Dialogs;

/// <summary>
/// Windows Image Acquisition (WIA 2.0) through late-bound COM (wiaaut.dll ships with Windows; nothing is loaded until a
/// scan starts). Supports flatbed and automatic document feeders (simplex/duplex), colour/greyscale/black-and-white and
/// resolution, plus the scanner manufacturer's own dialog. Transfers run on a dedicated STA thread.
/// </summary>
public static class ScannerService
{
    public sealed record Device(string Id, string Name, bool IsScanner);

    private const string FormatJpeg = "{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}";
    private const int WIA_ERROR_PAPER_EMPTY = unchecked((int)0x80210003);
    private const int WIA_ERROR_OFFLINE = unchecked((int)0x80210005);
    private const int WIA_ERROR_BUSY = unchecked((int)0x80210006);
    private const int WIA_ERROR_PAPER_JAM = unchecked((int)0x80210002);

    public static bool Available => OperatingSystem.IsWindows() && Type.GetTypeFromProgID("WIA.DeviceManager") != null;

    private static Task<T> Sta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>();
        var t = new Thread(() => { try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); } }) { IsBackground = true, Name = "WIA" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    public static Task<List<Device>> ListAsync() => Sta(() =>
    {
        var list = new List<Device>();
        var type = Type.GetTypeFromProgID("WIA.DeviceManager");
        if (type == null) return list;
        dynamic dm = Activator.CreateInstance(type)!;
        try
        {
            foreach (dynamic info in dm.DeviceInfos)
            {
                int kind = info.Type; // 1 = scanner, 2 = camera, 3 = video
                if (kind == 3) continue;
                string name = info.Properties["Name"].get_Value();
                list.Add(new Device((string)info.DeviceID, name, kind == 1));
            }
        }
        finally { Marshal.FinalReleaseComObject(dm); }
        return list;
    });

    public enum Source { Flatbed, Feeder, FeederDuplex }
    public enum ColourMode { Colour = 1, Greyscale = 2, BlackAndWhite = 4 }

    /// <summary>Scans one page (flatbed) or every page in the feeder, saving each as a JPEG in <paramref name="folder"/>.</summary>
    public static Task<List<string>> ScanAsync(string deviceId, Source source, ColourMode colour, int dpi, string folder, Action<int> pageDone, CancellationToken ct) => Sta(() =>
    {
        var files = new List<string>();
        dynamic dm = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.DeviceManager")!)!;
        dynamic? device = null;
        try
        {
            foreach (dynamic info in dm.DeviceInfos) if ((string)info.DeviceID == deviceId) { device = info.Connect(); break; }
            if (device == null) throw new InvalidOperationException("The scanner isn't available. Check it's switched on and connected.");
            // Document handling: 1 = feeder, 2 = flatbed, 4 = duplex.
            int handling = source switch { Source.Feeder => 1, Source.FeederDuplex => 1 | 4, _ => 2 };
            TrySet(device.Properties, 3088, handling);
            if (source != Source.Flatbed) TrySet(device.Properties, 3096, 1); // one page per transfer
            dynamic item = device.Items[1];
            TrySet(item.Properties, 6146, (int)colour);
            TrySet(item.Properties, 6147, dpi);
            TrySet(item.Properties, 6148, dpi);
            dynamic dialog = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.CommonDialog")!)!;
            int page = 0;
            while (!ct.IsCancellationRequested)
            {
                dynamic image;
                try { image = dialog.ShowTransfer(item, FormatJpeg, false); }
                catch (COMException ex) when (ex.HResult == WIA_ERROR_PAPER_EMPTY)
                {
                    if (page == 0 && source != Source.Flatbed) throw new InvalidOperationException("The document feeder is empty. Load pages and try again.");
                    break;
                }
                catch (COMException ex) when (ex.HResult is WIA_ERROR_OFFLINE or WIA_ERROR_BUSY or WIA_ERROR_PAPER_JAM)
                {
                    throw new InvalidOperationException(ex.HResult == WIA_ERROR_PAPER_JAM ? "Paper jam. Clear the scanner and try again." : "The scanner is offline or busy.");
                }
                var path = System.IO.Path.Combine(folder, $"scan-{DateTime.Now:HHmmss}-{++page:000}.jpg");
                image.SaveFile(path);
                Marshal.FinalReleaseComObject(image);
                files.Add(path);
                pageDone(page);
                if (source == Source.Flatbed) break;
            }
            Marshal.FinalReleaseComObject(dialog);
        }
        finally
        {
            if (device != null) Marshal.FinalReleaseComObject(device);
            Marshal.FinalReleaseComObject(dm);
        }
        return files;
    });

    /// <summary>The scanner's own dialog (manufacturer options) for a single acquisition.</summary>
    public static Task<List<string>> AcquireWithDialogAsync(string folder) => Sta(() =>
    {
        var files = new List<string>();
        dynamic dialog = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.CommonDialog")!)!;
        try
        {
            dynamic? image = dialog.ShowAcquireImage(0 /* any device */, 0, 0, FormatJpeg, false, true, false);
            if (image != null)
            {
                var path = System.IO.Path.Combine(folder, $"scan-{DateTime.Now:HHmmssfff}.jpg");
                image.SaveFile(path);
                files.Add(path);
                Marshal.FinalReleaseComObject(image);
            }
        }
        catch (COMException ex) when ((uint)ex.HResult == 0x80210015) { /* no device */ throw new InvalidOperationException("No scanner or camera was found."); }
        finally { Marshal.FinalReleaseComObject(dialog); }
        return files;
    });

    /// <summary>Imports pictures from a WIA camera device (many phones and cameras connected by USB).</summary>
    public static Task<List<string>> ImportFromCameraAsync(string deviceId, string folder) => Sta(() =>
    {
        var files = new List<string>();
        dynamic dm = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.DeviceManager")!)!;
        try
        {
            dynamic? device = null;
            foreach (dynamic info in dm.DeviceInfos) if ((string)info.DeviceID == deviceId) { device = info.Connect(); break; }
            if (device == null) throw new InvalidOperationException("The device isn't available.");
            dynamic dialog = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.CommonDialog")!)!;
            // Let the user pick which pictures to import with Windows' picture selection dialog.
            dynamic items = dialog.ShowSelectItems(device, 0, 0, false, false, false);
            foreach (dynamic it in items)
            {
                dynamic img = it.Transfer(FormatJpeg);
                var path = System.IO.Path.Combine(folder, $"photo-{files.Count + 1:000}.jpg");
                img.SaveFile(path);
                files.Add(path);
                Marshal.FinalReleaseComObject(img);
            }
            Marshal.FinalReleaseComObject(dialog);
            Marshal.FinalReleaseComObject(device);
        }
        finally { Marshal.FinalReleaseComObject(dm); }
        return files;
    });

    private static void TrySet(dynamic props, int id, object value)
    {
        try { foreach (dynamic p in props) if ((int)p.PropertyID == id) { p.set_Value(value); return; } } catch { /* not supported by this device */ }
    }
}

/// <summary>
/// Scan to PDF: scan from a flatbed or feeder (or import photos), review pages (rotate, crop, reorder, delete), then
/// combine into one PDF with optional OCR — through the shared workflow engine (images-to-pdf → ocr → save).
/// </summary>
public sealed class ScanWindow : Window
{
    public static void Open(ToolLaunch l) => new ScanWindow(l).Show();

    private readonly ToolLaunch _launch;
    private readonly string _work = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-scan-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _pages = new();
    private readonly WrapPanel _grid = new();
    private readonly ComboBox _device = new() { MinWidth = 220 };
    private readonly ComboBox _source = new(), _colour = new(), _dpi = new(), _paper = new();
    private readonly CheckBox _ocr = new() { Content = "Make text searchable (OCR)", IsChecked = true };
    private readonly TextBox _name = new() { Text = "Scan " + DateTime.Now.ToString("yyyy-MM-dd") };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private List<ScannerService.Device> _devices = new();
    private CancellationTokenSource? _cts;

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    private ScanWindow(ToolLaunch l)
    {
        _launch = l;
        Directory.CreateDirectory(_work);
        Owner = l.Main;
        Title = "Scan to PDF — i ♡ tools";
        Background = R("PanelBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(1080, wa.Width - 40); Height = Math.Min(760, wa.Height - 40);
        MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AllowDrop = true;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark);
        Closed += (_, _) => { _cts?.Cancel(); try { Directory.Delete(_work, true); } catch { } };
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] f) AddImages(f.Where(x => ToolRunner.IsImage(System.IO.Path.GetExtension(x)))); };

        var root = new DockPanel();
        // Controls column
        var side = new StackPanel { Margin = new Thickness(20, 18, 14, 18), Width = 290 };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var icon = Dashboard.ToolIcon(ToolSuite.Find("scan")!, 36); icon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(icon, Dock.Left); head.Children.Add(icon);
        head.Children.Add(new TextBlock { Text = "Scan to PDF", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
        side.Children.Add(head);
        void Label(string t) => side.Children.Add(new TextBlock { Text = t, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 10, 0, 4), Foreground = R("TextPrimary") });
        Label("Scanner");
        var devRow = new DockPanel();
        var refresh = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Refresh devices" };
        refresh.Click += async (_, _) => await LoadDevicesAsync();
        DockPanel.SetDock(refresh, Dock.Right);
        devRow.Children.Add(refresh); devRow.Children.Add(_device);
        side.Children.Add(devRow);
        Label("Source");
        foreach (var s in new[] { "Flatbed", "Document feeder", "Document feeder (both sides)" }) _source.Items.Add(s);
        _source.SelectedIndex = 0; side.Children.Add(_source);
        Label("Colour");
        foreach (var s in new[] { "Colour", "Greyscale", "Black and white" }) _colour.Items.Add(s);
        _colour.SelectedIndex = 1; side.Children.Add(_colour);
        Label("Resolution");
        foreach (var s in new[] { "150 dpi", "200 dpi", "300 dpi", "600 dpi" }) _dpi.Items.Add(s);
        _dpi.SelectedIndex = 2; side.Children.Add(_dpi);
        var scan = Ui.Btn("Scan", true, true);
        scan.HorizontalAlignment = HorizontalAlignment.Stretch; scan.Margin = new Thickness(0, 14, 0, 0);
        scan.Click += async (_, _) => await ScanAsync();
        side.Children.Add(scan);
        var dlg = new Button { Content = "Use the scanner's own dialog…", Margin = new Thickness(0, 8, 0, 0) };
        dlg.Click += async (_, _) => { try { AddImages(await ScannerService.AcquireWithDialogAsync(_work)); } catch (Exception ex) { _status.Text = ex.Message; } };
        side.Children.Add(dlg);
        side.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 8) });
        Label("Photos from a phone or camera");
        var photos = new Button { Content = "Add photos…" };
        photos.Click += async (_, _) => AddImages(await AppServices.Dialogs.OpenAsync(this, "Choose photos", true, FileFilter.Images));
        side.Children.Add(photos);
        var camera = new Button { Content = "Import from connected phone/camera…", Margin = new Thickness(0, 6, 0, 0) };
        camera.Click += async (_, _) => await ImportCameraAsync();
        side.Children.Add(camera);
        side.Children.Add(Ui.Text("Phone photos also arrive through Phone Link, OneDrive or a USB cable — drop them here.", 11.5, secondary: true));
        side.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 8) });
        Label("PDF");
        foreach (var s in new[] { "A4", "Letter", "Fit to image" }) _paper.Items.Add(s);
        _paper.SelectedIndex = 0; side.Children.Add(_paper);
        side.Children.Add(_ocr);
        _ocr.Margin = new Thickness(0, 8, 0, 0);
        if (AppServices.Ocr == null) { _ocr.IsChecked = false; _ocr.IsEnabled = false; _ocr.ToolTip = "No OCR engine on this PC"; }
        Label("File name");
        side.Children.Add(_name);
        var create = Ui.Btn("Create PDF", true);
        create.HorizontalAlignment = HorizontalAlignment.Stretch; create.Margin = new Thickness(0, 14, 0, 0);
        create.Click += async (_, _) => await CreateAsync();
        side.Children.Add(create);
        _status.Foreground = R("TextSecondary");
        _status.Margin = new Thickness(0, 10, 0, 0);
        side.Children.Add(_status);
        var sideScroll = new ScrollViewer { Content = side, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        DockPanel.SetDock(sideScroll, Dock.Left);
        root.Children.Add(sideScroll);
        root.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(14, 18, 20, 18), Child = _grid }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = R("ViewerBg") });
        Content = root;
        Loaded += async (_, _) => { await LoadDevicesAsync(); AddImages(l.Files.Where(f => ToolRunner.IsImage(System.IO.Path.GetExtension(f)))); RenderPages(); };
    }

    private async Task LoadDevicesAsync()
    {
        _device.Items.Clear();
        if (!ScannerService.Available) { _device.Items.Add("Scanning isn't available on this PC"); _device.SelectedIndex = 0; _device.IsEnabled = false; return; }
        try { _devices = await ScannerService.ListAsync(); } catch (Exception ex) { _status.Text = "Couldn't list scanners: " + ex.Message; _devices = new(); }
        foreach (var d in _devices) _device.Items.Add((d.IsScanner ? "" : "📷 ") + d.Name);
        if (_devices.Count == 0) { _device.Items.Add("No scanner found — connect one and refresh"); _device.IsEnabled = false; }
        else _device.IsEnabled = true;
        _device.SelectedIndex = 0;
    }

    private async Task ScanAsync()
    {
        if (_devices.Count == 0 || _device.SelectedIndex < 0 || _device.SelectedIndex >= _devices.Count) { _status.Text = "Connect a scanner, or use “Add photos…”."; return; }
        var dev = _devices[_device.SelectedIndex];
        if (!dev.IsScanner) { await ImportCameraAsync(); return; }
        _cts = new CancellationTokenSource();
        _status.Text = "Scanning…";
        try
        {
            var src = (ScannerService.Source)_source.SelectedIndex;
            var colour = _colour.SelectedIndex switch { 0 => ScannerService.ColourMode.Colour, 2 => ScannerService.ColourMode.BlackAndWhite, _ => ScannerService.ColourMode.Greyscale };
            int dpi = int.Parse(((string)_dpi.SelectedItem).Split(' ')[0]);
            var files = await ScannerService.ScanAsync(dev.Id, src, colour, dpi, _work, n => Dispatcher.BeginInvoke(() => _status.Text = $"Scanned page {n}…"), _cts.Token);
            AddImages(files);
            _status.Text = $"{files.Count} page(s) scanned. {(src == ScannerService.Source.Flatbed ? "Place the next page and scan again, or create the PDF." : "")}";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task ImportCameraAsync()
    {
        var cam = _devices.FirstOrDefault(d => !d.IsScanner);
        if (cam == null) { _status.Text = "No phone or camera is connected through Windows Image Acquisition. Use “Add photos…” instead."; return; }
        try { AddImages(await ScannerService.ImportFromCameraAsync(cam.Id, _work)); } catch (Exception ex) { _status.Text = ex.Message; }
    }

    private void AddImages(IEnumerable<string> files)
    {
        foreach (var f in files)
        {
            // Work on copies: rotation and cropping never touch the user's originals.
            var copy = System.IO.Path.Combine(_work, $"{_pages.Count + 1:000}-{Guid.NewGuid():N}{System.IO.Path.GetExtension(f)}");
            if (!f.StartsWith(_work, StringComparison.OrdinalIgnoreCase)) File.Copy(f, copy); else copy = f;
            _pages.Add(copy);
        }
        RenderPages();
    }

    private void RenderPages()
    {
        _grid.Children.Clear();
        if (_pages.Count == 0)
        {
            _grid.Children.Add(new TextBlock { Text = "Scanned pages and photos appear here. Drop images on this window to add them.", Foreground = R("TextSecondary"), FontSize = 14, Margin = new Thickness(20) });
            return;
        }
        for (int i = 0; i < _pages.Count; i++)
        {
            int idx = i; var path = _pages[i];
            var bi = new BitmapImage();
            bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 180; bi.UriSource = new Uri(path); bi.EndInit(); bi.Freeze();
            var sp = new StackPanel { Width = 190, Margin = new Thickness(0, 0, 14, 14) };
            sp.Children.Add(new Border { Background = Brushes.White, Padding = new Thickness(4), Child = new Image { Source = bi, Height = 230, Stretch = Stretch.Uniform } });
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            void B(string glyph, string tip, Action a) { var b = new Button { Content = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), ToolTip = tip, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, Margin = new Thickness(2, 0, 2, 0) }; b.Click += (_, _) => a(); bar.Children.Add(b); }
            B("", "Move left", () => { if (idx > 0) { (_pages[idx - 1], _pages[idx]) = (_pages[idx], _pages[idx - 1]); RenderPages(); } });
            B("", "Rotate", () => { Transform(path, b => Rotate(b, 90)); RenderPages(); });
            B("", "Crop", () => { if (CropImageWindow.Crop(this, path)) RenderPages(); });
            B("", "Delete", () => { _pages.RemoveAt(idx); RenderPages(); });
            B("", "Move right", () => { if (idx < _pages.Count - 1) { (_pages[idx + 1], _pages[idx]) = (_pages[idx], _pages[idx + 1]); RenderPages(); } });
            sp.Children.Add(bar);
            sp.Children.Add(new TextBlock { Text = $"Page {idx + 1}", HorizontalAlignment = HorizontalAlignment.Center, Foreground = R("TextSecondary"), FontSize = 12 });
            _grid.Children.Add(sp);
        }
    }

    internal static void Transform(string path, Func<SKBitmap, SKBitmap> f)
    {
        using var src = SKBitmap.Decode(path);
        if (src == null) return;
        using var dst = f(src);
        File.WriteAllBytes(path, Core.Editing.ImageEditor.Encode(dst, SKEncodedImageFormat.Jpeg, 92));
    }

    private static SKBitmap Rotate(SKBitmap b, int degrees)
    {
        var r = new SKBitmap(b.Height, b.Width);
        using var c = new SKCanvas(r);
        c.Translate(r.Width, 0);
        c.RotateDegrees(degrees);
        c.DrawBitmap(b, 0, 0);
        return r;
    }

    private async Task CreateAsync()
    {
        if (_pages.Count == 0) { _status.Text = "Scan or add at least one page."; return; }
        var folder = AppServices.Settings.LastToolOutputFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var target = await AppServices.Dialogs.SaveAsync(this, "Save scanned PDF", (_name.Text.Trim().Length > 0 ? _name.Text.Trim() : "Scan") + ".pdf", folder, FileFilter.Pdf);
        if (target == null) return;
        var wf = new WorkflowDefinition
        {
            Name = System.IO.Path.GetFileNameWithoutExtension(target),
            Steps =
            {
                new("images-to-pdf", ("paper", _paper.SelectedIndex switch { 1 => "Letter", 2 => "Fit image", _ => "A4" })),
            },
        };
        if (_ocr.IsChecked == true) wf.Steps.Add(new WorkflowStep("ocr", ("deskew", "true")));
        wf.Steps.Add(new WorkflowStep("save", ("folder", System.IO.Path.GetDirectoryName(target)!), ("name", System.IO.Path.GetFileNameWithoutExtension(target))));
        var pages = _pages.ToList();
        _status.Text = "Creating the PDF…";
        var task = AppServices.Tasks.Run("Scan to PDF — " + System.IO.Path.GetFileName(target), "scan", async t =>
        {
            var res = await WorkflowRunner.RunAsync(wf, pages, new WorkflowContext
            {
                Ocr = _ocr.IsChecked == true ? AppServices.Ocr : null, OcrLanguage = AppServices.Settings.OcrLanguage, Token = t.Token,
                Progress = new Progress<WorkflowProgress>(p => t.Report((p.StepIndex + p.Fraction) / p.StepCount, p.Message)),
            });
            if (!res.Succeeded) throw new InvalidOperationException(res.Error ?? "Couldn't create the PDF.");
            foreach (var o in res.Outputs) await Dispatcher.InvokeAsync(() => t.Outputs.Add(o));
            await AppServices.Finder.NotifyExportedAsync(res.Outputs);
            await Dispatcher.InvokeAsync(async () => { _status.Text = "Saved " + System.IO.Path.GetFileName(res.Outputs[0]); await _launch.Main.OpenFilesAsync(res.Outputs.Take(1)); });
        });
        await Task.CompletedTask;
        _ = task;
    }
}

/// <summary>Drag a rectangle over the image to crop it (works on the scan copy).</summary>
public static class CropImageWindow
{
    public static bool Crop(Window owner, string path)
    {
        var w = Ui.MakeWindow("Crop", 760, owner, resizable: true);
        w.SizeToContent = SizeToContent.Manual; w.Width = 760; w.Height = 680;
        var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.DecodePixelWidth = 1200; bi.UriSource = new Uri(path); bi.EndInit(); bi.Freeze();
        var img = new Image { Source = bi, Stretch = Stretch.Uniform };
        var canvas = new Canvas { Background = Brushes.Transparent, Cursor = Cursors.Cross };
        var rect = new Rectangle { Stroke = new SolidColorBrush(Color.FromRgb(10, 132, 255)), StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(40, 10, 132, 255)), Visibility = Visibility.Collapsed };
        canvas.Children.Add(rect);
        var host = new Grid { Margin = new Thickness(16) };
        host.Children.Add(img); host.Children.Add(canvas);
        Point start = default; bool dragging = false; Rect sel = Rect.Empty;
        canvas.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(canvas); dragging = true; canvas.CaptureMouse(); rect.Visibility = Visibility.Visible; };
        canvas.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var p = e.GetPosition(canvas);
            sel = new Rect(start, p);
            Canvas.SetLeft(rect, sel.X); Canvas.SetTop(rect, sel.Y); rect.Width = sel.Width; rect.Height = sel.Height;
        };
        canvas.MouseLeftButtonUp += (_, _) => { dragging = false; canvas.ReleaseMouseCapture(); };
        bool ok = false;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16, 0, 16, 16) };
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        var apply = Ui.Btn("Crop", true, true);
        apply.Click += (_, _) =>
        {
            if (sel.Width < 10 || sel.Height < 10) { w.Close(); return; }
            // Map the selection from the displayed image to the bitmap.
            var shown = new Rect(img.TranslatePoint(new Point(0, 0), canvas), new Size(img.ActualWidth, img.ActualHeight));
            var inter = Rect.Intersect(sel, shown);
            if (inter.IsEmpty) { w.Close(); return; }
            ScanWindow.Transform(path, b =>
            {
                double sx = b.Width / shown.Width, sy = b.Height / shown.Height;
                var r = SKRectI.Create((int)((inter.X - shown.X) * sx), (int)((inter.Y - shown.Y) * sy), (int)(inter.Width * sx), (int)(inter.Height * sy));
                var outBmp = new SKBitmap(r.Width, r.Height);
                b.ExtractSubset(outBmp, r);
                return outBmp.Copy();
            });
            ok = true; w.Close();
        };
        buttons.Children.Add(cancel); buttons.Children.Add(apply);
        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(new TextBlock { Text = "Drag over the area to keep.", Margin = new Thickness(16, 12, 16, 0), Foreground = (Brush)Application.Current.FindResource("TextSecondary") }.Also(t => DockPanel.SetDock(t, Dock.Top)));
        root.Children.Add(host);
        w.Content = root;
        w.ShowDialog();
        return ok;
    }
}
