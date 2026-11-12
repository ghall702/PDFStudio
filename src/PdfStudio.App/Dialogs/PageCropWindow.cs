using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using PdfStudio.Services;
using PdfStudio.Views;

namespace PdfStudio.Dialogs;

/// <summary>
/// Crop PDF: drag the area to keep on a page preview, or type exact margins (mm); apply to the current page, the
/// selected pages or every page. Sets each page's crop box (content outside stays in the file, invisible; use Redact to
/// remove it). One undo step per page.
/// </summary>
public static class PageCropWindow
{
    public static void Show(MainWindow main, DocumentView view)
    {
        var doc = view.Document;
        int page = view.View.CurrentPage;
        var geo = doc.GetGeometry(page);
        var w = Ui.MakeWindow("Crop PDF", 900, main, resizable: true);
        w.SizeToContent = SizeToContent.Manual;
        w.Width = Math.Min(900, SystemParameters.WorkArea.Width - 40); w.Height = Math.Min(760, SystemParameters.WorkArea.Height - 40);
        var root = new DockPanel { Margin = new Thickness(18) };

        // Options
        var side = new StackPanel { Width = 250, Margin = new Thickness(16, 0, 0, 0) };
        DockPanel.SetDock(side, Dock.Right);
        side.Children.Add(new TextBlock { Text = "Margins to remove (mm)", FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.FindResource("TextPrimary"), Margin = new Thickness(0, 0, 0, 6) });
        var boxes = new Dictionary<string, TextBox>();
        foreach (var k in new[] { "Top", "Bottom", "Left", "Right" })
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(new TextBlock { Text = k, Width = 60, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.FindResource("TextPrimary") });
            var tb = new TextBox { Text = "0" };
            row.Children.Add(tb);
            boxes[k] = tb;
            side.Children.Add(row);
        }
        side.Children.Add(new TextBlock { Text = "Apply to", FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.FindResource("TextPrimary"), Margin = new Thickness(0, 12, 0, 6) });
        var selected = view.ExplicitSelectedPages;
        var scope = new ComboBox();
        scope.Items.Add($"This page ({page + 1})");
        if (selected.Count > 1) scope.Items.Add($"Selected pages ({selected.Count})");
        scope.Items.Add($"All pages ({doc.PageCount})");
        scope.Items.Add("Pages…");
        scope.SelectedIndex = 0;
        side.Children.Add(scope);
        var range = new TextBox { Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed, ToolTip = "e.g. 2-5, 9" };
        side.Children.Add(range);
        scope.SelectionChanged += (_, _) => range.Visibility = (scope.SelectedItem as string) == "Pages…" ? Visibility.Visible : Visibility.Collapsed;
        side.Children.Add(Ui.Text("Margins are measured on each page's visible edges, so mixed page sizes crop consistently. Undo (Ctrl+Z) restores pages.", 11.5, secondary: true).Also(t => t.Margin = new Thickness(0, 12, 0, 0)));
        var reset = new Button { Content = "Reset", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        side.Children.Add(reset);
        root.Children.Add(side);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        var apply = Ui.Btn("Crop", true, true);
        buttons.Children.Add(cancel); buttons.Children.Add(apply);
        root.Children.Add(buttons);

        // Page preview with a draggable selection
        var img = new Image { Stretch = Stretch.Uniform };
        var canvas = new Canvas { Background = Brushes.Transparent, Cursor = Cursors.Cross, ClipToBounds = true };
        var shade = new System.Windows.Shapes.Path { Fill = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), IsHitTestVisible = false };
        var rect = new Rectangle { Stroke = new SolidColorBrush(Color.FromRgb(10, 132, 255)), StrokeThickness = 2, IsHitTestVisible = false };
        canvas.Children.Add(shade); canvas.Children.Add(rect);
        var host = new Grid { Background = (Brush)Application.Current.FindResource("ViewerBg") };
        host.Children.Add(img); host.Children.Add(canvas);
        root.Children.Add(host);
        w.Content = root;

        // Selection in displayed page points.
        double pw = geo.DisplayWidth, ph = geo.DisplayHeight;
        double t = 0, b = 0, l = 0, r = 0; // margins in points
        bool sync = false;
        Rect Shown() { var p = img.TranslatePoint(new Point(0, 0), canvas); return new Rect(p, new Size(img.ActualWidth, img.ActualHeight)); }
        void Draw()
        {
            var s = Shown();
            if (s.Width <= 0) return;
            double k = s.Width / pw;
            var sel = new Rect(s.X + l * k, s.Y + t * k, Math.Max(1, s.Width - (l + r) * k), Math.Max(1, s.Height - (t + b) * k));
            Canvas.SetLeft(rect, sel.X); Canvas.SetTop(rect, sel.Y); rect.Width = sel.Width; rect.Height = sel.Height;
            shade.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(s), new RectangleGeometry(sel));
        }
        void ToBoxes()
        {
            sync = true;
            boxes["Top"].Text = (t / 72 * 25.4).ToString("0.#"); boxes["Bottom"].Text = (b / 72 * 25.4).ToString("0.#");
            boxes["Left"].Text = (l / 72 * 25.4).ToString("0.#"); boxes["Right"].Text = (r / 72 * 25.4).ToString("0.#");
            sync = false;
        }
        foreach (var (k, tb) in boxes)
            tb.TextChanged += (_, _) =>
            {
                if (sync || !double.TryParse(tb.Text, out var mm)) return;
                double v = Math.Max(0, mm / 25.4 * 72);
                switch (k) { case "Top": t = v; break; case "Bottom": b = v; break; case "Left": l = v; break; default: r = v; break; }
                Draw();
            };
        reset.Click += (_, _) => { t = b = l = r = 0; ToBoxes(); Draw(); };
        Point start = default; bool dragging = false;
        canvas.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(canvas); dragging = true; canvas.CaptureMouse(); };
        canvas.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var s = Shown(); var p = e.GetPosition(canvas);
            var sel = Rect.Intersect(new Rect(start, p), s);
            if (sel.IsEmpty || sel.Width < 4 || sel.Height < 4) return;
            double k = pw / s.Width;
            l = (sel.X - s.X) * k; t = (sel.Y - s.Y) * k; r = (s.Right - sel.Right) * k; b = (s.Bottom - sel.Bottom) * k;
            ToBoxes(); Draw();
        };
        canvas.MouseLeftButtonUp += (_, _) => { dragging = false; canvas.ReleaseMouseCapture(); };
        img.SizeChanged += (_, _) => Draw();
        w.Loaded += async (_, _) =>
        {
            var png = await Task.Run(() =>
            {
                using var buf = doc.RenderPage(page, 1000 / Math.Max(pw, ph), Core.Documents.RenderOptions.Display, GatePriority.Interactive);
                return buf != null ? Core.Tools.PageImageExporter.Encode(buf, Core.Tools.PageImageFormat.Png, 90, 96, false) : null;
            });
            if (png != null) img.Source = WpfBitmaps.FromEncoded(png);
        };
        apply.Click += (_, _) =>
        {
            if (t + b <= 0 && l + r <= 0) { w.Close(); return; }
            List<int> pages;
            var sc = scope.SelectedItem as string ?? "";
            try
            {
                pages = sc.StartsWith("All") ? Enumerable.Range(0, doc.PageCount).ToList()
                    : sc.StartsWith("Selected") ? selected.ToList()
                    : sc == "Pages…" ? Core.Tools.PageRange.Parse(range.Text, doc.PageCount)
                    : new List<int> { page };
            }
            catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
            var skipped = new List<int>();
            var valid = pages.Where(p => { var g = doc.GetGeometry(p); bool ok = g.DisplayWidth - l - r > 10 && g.DisplayHeight - t - b > 10; if (!ok) skipped.Add(p); return ok; }).ToList();
            doc.CropPages(valid, i =>
            {
                var g = doc.GetGeometry(i);
                var keep = g.ToPdf((float)l, (float)t, (float)(g.DisplayWidth - l - r), (float)(g.DisplayHeight - t - b));
                return (keep.Left, keep.Bottom, keep.Right, keep.Top);
            });
            w.Close();
            main.ShowToast($"Cropped {valid.Count} page(s)" + (skipped.Count > 0 ? $"; {skipped.Count} too small, left unchanged" : "") + " — Ctrl+Z to undo");
        };
        w.ShowDialog();
    }
}
