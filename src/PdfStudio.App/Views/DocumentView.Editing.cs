using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfStudio.Controls;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Dialogs;
using PdfStudio.Infrastructure;
using PdfStudio.Services;
using PdfStudio.ViewModels;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PdfStudio.Views;

public partial class DocumentView
{
    private FrameworkElement? _inspector;

    // ------------------------------------------------------------------ inline text editing

    private TextBox? _textEditor;
    private int _editPage = -1;
    private TextStyle _editStyle = new();

    public void BeginTextEdit(int page, Core.Editing.TextBlock block)
    {
        CommitTextEdit();
        _editPage = page;
        _editBlockData = block;
        _editStyle = new TextStyle();
        var f = block.First;
        var family = TextMeasurerFamily(f.FamilyName);
        _textEditor = new TextBox
        {
            Text = block.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(1.5),
            BorderBrush = (Brush)FindResource("Accent"), Background = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), Padding = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb((byte)f.R, (byte)f.G, (byte)f.B)), FontFamily = new FontFamily(family),
            FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal, FontStyle = f.Italic ? FontStyles.Italic : FontStyles.Normal,
        };
        _textEditor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { CancelTextEdit(); e.Handled = true; }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || _editBlockData!.Lines.Count == 1 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) { CommitTextEdit(); e.Handled = true; }
        };
        _textEditor.LostKeyboardFocus += (_, e) => { if (e.NewFocus is DependencyObject d && IsInInspector(d)) return; Dispatcher.BeginInvoke(() => { if (_textEditor != null && !_textEditor.IsKeyboardFocusWithin && !InspectorHasFocus()) CommitTextEdit(); }); };
        EditorLayer.Children.Add(_textEditor);
        PositionEditors();
        _textEditor.Focus();
        _textEditor.SelectAll();
        ShowTextInspector(block);
    }

    private Core.Editing.TextBlock? _editBlockData;

    private static string TextMeasurerFamily(string pdfFamily)
    {
        var face = FontResolver.Find(pdfFamily, false, false);
        return face?.Family ?? (FontResolver.LooksSerif(pdfFamily) ? "Times New Roman" : FontResolver.LooksMono(pdfFamily) ? "Consolas" : "Segoe UI");
    }

    private void PositionEditors()
    {
        if (_textEditor != null && _editBlockData != null && _editPage >= 0)
        {
            var g = Document.GetGeometry(_editPage);
            var (x, y, w, h) = g.ToDisplay(_editBlockData.Bounds);
            var r = View.ViewRect(_editPage, new Rect(x - 2, y - 2, w + 8, h + 6));
            Canvas.SetLeft(_textEditor, r.X); Canvas.SetTop(_textEditor, r.Y);
            _textEditor.Width = Math.Max(60, r.Width);
            _textEditor.MinHeight = r.Height;
            _textEditor.FontSize = Math.Max(4, (_editStyle.FontSize ?? _editBlockData.FontSize) * View.PointsToDip(_editPage));
        }
        foreach (var fe in _formControls) if (fe.Tag is (int page, Rect pts)) { var r = View.ViewRect(page, pts); Canvas.SetLeft(fe, r.X); Canvas.SetTop(fe, r.Y); fe.Width = Math.Max(10, r.Width); fe.Height = Math.Max(10, r.Height); }
    }

    private void CancelTextEdit()
    {
        if (_textEditor == null) return;
        EditorLayer.Children.Remove(_textEditor);
        _textEditor = null; _editBlockData = null; _editPage = -1;
        CloseInspector();
        View.Focus();
    }

    public void CommitTextEdit()
    {
        if (_textEditor == null || _editBlockData == null) return;
        var text = _textEditor.Text.Replace("\r\n", "\n");
        var block = _editBlockData; int page = _editPage; var style = _editStyle;
        bool changed = text != block.Text || style != new TextStyle();
        EditorLayer.Children.Remove(_textEditor);
        _textEditor = null; _editBlockData = null; _editPage = -1;
        CloseInspector();
        if (!changed) return;
        try
        {
            if (text.Trim().Length == 0) TextEditor.DeleteBlock(Document, page, block);
            else
            {
                var r = TextEditor.ReplaceText(Document, page, block, text, style);
                if (r.Warning != null) SetStatus(r.Warning);
            }
            _edit.Invalidate();
        }
        catch (Exception ex) { Ui.Message("Couldn't edit text", ex.Message); }
        View.Focus();
    }

    private bool IsInInspector(DependencyObject d) => _inspector != null && (d == _inspector || _inspector.IsAncestorOf(d));
    private bool InspectorHasFocus() => _inspector?.IsKeyboardFocusWithin == true;

    private StackPanel InspectorShell(string title, out StackPanel body)
    {
        var root = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var close = new Button { Content = Glyphs.Close, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        close.Click += (_, _) => { CancelTextEdit(); CloseInspector(); _edit.SetSelectedImage(-1, null); View.InvalidateOverlay(); };
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H3") });
        root.Children.Add(head);
        body = new StackPanel();
        root.Children.Add(body);
        return root;
    }

    private void ShowInspector(FrameworkElement content)
    {
        _inspector = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (!Tab.CopilotOpen) UpdateRightPanel();
    }

    private void CloseInspector() { _inspector = null; if (!Tab.CopilotOpen) UpdateRightPanel(); }

    private void ShowTextInspector(Core.Editing.TextBlock block)
    {
        var root = InspectorShell("Text", out var body);
        var f = block.First;
        var fonts = new ComboBox { IsEditable = true, ItemsSource = FontResolver.FamilyNames.ToList(), Text = TextMeasurerFamily(f.FamilyName) };
        fonts.LostFocus += (_, _) => { if (!string.IsNullOrWhiteSpace(fonts.Text) && !fonts.Text.Equals(TextMeasurerFamily(f.FamilyName), StringComparison.OrdinalIgnoreCase)) { _editStyle = _editStyle with { FontFamily = fonts.Text }; if (_textEditor != null) _textEditor.FontFamily = new FontFamily(fonts.Text); } };
        fonts.SelectionChanged += (_, _) => { if (fonts.SelectedItem is string s2) { _editStyle = _editStyle with { FontFamily = s2 }; if (_textEditor != null) _textEditor.FontFamily = new FontFamily(s2); } };
        body.Children.Add(Label("Font"));
        body.Children.Add(fonts);
        body.Children.Add(Ui.Text(f.Embedded ? $"Original: {f.BaseFontName} (embedded{(f.BaseFontName.Length > 7 && f.BaseFontName[6] == '+' ? ", subset" : "")})" : $"Original: {f.BaseFontName}", 11, secondary: true));

        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var size = new TextBox { Text = block.FontSize.ToString("0.#"), Width = 60 };
        size.TextChanged += (_, _) => { if (float.TryParse(size.Text, out var v) && v is > 2 and < 400) { _editStyle = _editStyle with { FontSize = v }; PositionEditors(); } };
        sizeRow.Children.Add(size);
        sizeRow.Children.Add(new TextBlock { Text = "pt", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 16, 0), Foreground = (Brush)FindResource("TextSecondary") });
        var bold = new System.Windows.Controls.Primitives.ToggleButton { Content = "B", FontWeight = FontWeights.Bold, Width = 32, IsChecked = f.Bold };
        var italic = new System.Windows.Controls.Primitives.ToggleButton { Content = "I", FontStyle = FontStyles.Italic, Width = 32, IsChecked = f.Italic, Margin = new Thickness(4, 0, 0, 0) };
        bold.Click += (_, _) => { _editStyle = _editStyle with { Bold = bold.IsChecked }; if (_textEditor != null) _textEditor.FontWeight = bold.IsChecked == true ? FontWeights.Bold : FontWeights.Normal; };
        italic.Click += (_, _) => { _editStyle = _editStyle with { Italic = italic.IsChecked }; if (_textEditor != null) _textEditor.FontStyle = italic.IsChecked == true ? FontStyles.Italic : FontStyles.Normal; };
        sizeRow.Children.Add(bold); sizeRow.Children.Add(italic);
        body.Children.Add(sizeRow);

        body.Children.Add(Label("Colour"));
        var colors = new WrapPanel();
        foreach (var hex in new[] { $"#{f.R:X2}{f.G:X2}{f.B:X2}", "#000000", "#1D1D1F", "#0A84FF", "#E5383B", "#34C759", "#FF9500", "#5856D6", "#FFFFFF" }.Distinct())
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var b = new Button { Width = 24, Height = 24, Margin = new Thickness(0, 0, 6, 6), Background = new SolidColorBrush(c), BorderBrush = (Brush)FindResource("Separator"), Padding = new Thickness(0), MinHeight = 0, ToolTip = hex };
            b.Click += (_, _) => { _editStyle = _editStyle with { Color = (c.R, c.G, c.B) }; if (_textEditor != null) _textEditor.Foreground = new SolidColorBrush(c); };
            colors.Children.Add(b);
        }
        body.Children.Add(colors);

        body.Children.Add(Label("Alignment"));
        var align = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (glyph, a) in new[] { ("", TextAlign.Left), ("", TextAlign.Center), ("", TextAlign.Right) })
        {
            var b = new Button { Content = glyph, FontFamily = (FontFamily)FindResource("IconFont"), Width = 36, Margin = new Thickness(0, 0, 4, 0) };
            b.Click += (_, _) => { _editStyle = _editStyle with { Alignment = a }; if (_textEditor != null) _textEditor.TextAlignment = a switch { TextAlign.Center => TextAlignment.Center, TextAlign.Right => TextAlignment.Right, _ => TextAlignment.Left }; };
            align.Children.Add(b);
        }
        body.Children.Add(align);

        body.Children.Add(Label("Opacity"));
        var op = new Slider { Minimum = 0.1, Maximum = 1, Value = f.A / 255.0 };
        op.ValueChanged += (_, _) => _editStyle = _editStyle with { Opacity = (float)op.Value };
        body.Children.Add(op);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        var done = new Button { Content = "Done", Style = (Style)FindResource("AccentButton"), Padding = new Thickness(16, 5, 16, 5) };
        done.Click += (_, _) => CommitTextEdit();
        var cancel = new Button { Content = "Cancel", Margin = new Thickness(8, 0, 0, 0) };
        cancel.Click += (_, _) => CancelTextEdit();
        var del = new Button { Content = "Delete", Margin = new Thickness(8, 0, 0, 0), Foreground = (Brush)FindResource("Danger") };
        del.Click += (_, _) => { var b = _editBlockData; int p = _editPage; CancelTextEdit(); if (b != null) TextEditor.DeleteBlock(Document, p, b); _edit.Invalidate(); };
        row.Children.Add(done); row.Children.Add(cancel); row.Children.Add(del);
        body.Children.Add(row);
        body.Children.Add(Ui.Text("Enter (single line) or Ctrl+Enter applies; Esc cancels. The original font is reused whenever it contains every character you type.", 11, secondary: true));
        ShowInspector(root);
    }

    private TextBlock Label(string t) => new() { Text = t, Style = (Style)FindResource("PanelSectionHeader") };

    // ------------------------------------------------------------------ images

    private int _imagePage = -1;
    private PageImage? _image;
    public bool HasSelectedImage => _image != null;

    public void SelectImage(int page, PageImage image)
    {
        CommitTextEdit();
        _imagePage = page; _image = image;
        var root = InspectorShell("Image", out var body);
        var preview = new Image { Height = 170, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 0, 8) };
        var frame = new Border { Background = (Brush)FindResource("CardBg"), CornerRadius = new CornerRadius(8), Padding = new Thickness(6), Child = preview };
        body.Children.Add(frame);
        _ = Task.Run(() => ImageEditor.Export(Document, page, image)).ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.Invoke(() => preview.Source = WpfBitmaps.FromEncoded(t.Result.data, 520)); });
        body.Children.Add(Ui.Text($"{image.PixelWidth} × {image.PixelHeight} px · {(image.Filter == "DCTDecode" ? "JPEG" : image.Filter == "JPXDecode" ? "JPEG 2000" : "lossless")} · {image.EffectiveDpi:0} dpi on page", 11.5, secondary: true));
        var rot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 10) };
        var left = new Button { Content = "", FontFamily = (FontFamily)FindResource("IconFont"), Width = 40, ToolTip = "Rotate left", RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(-1, 1) };
        var right = new Button { Content = "", FontFamily = (FontFamily)FindResource("IconFont"), Width = 40, ToolTip = "Rotate right", Margin = new Thickness(10, 0, 0, 0) };
        left.Click += (_, _) => ImageOp("Rotate", () => ImageEditor.Rotate(Document, _imagePage, _image!, -1));
        right.Click += (_, _) => ImageOp("Rotate", () => ImageEditor.Rotate(Document, _imagePage, _image!, 1));
        rot.Children.Add(left); rot.Children.Add(right);
        body.Children.Add(rot);
        Button Wide(string glyph, string text, Action a)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = text });
            var b = new Button { Content = sp, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(10, 7, 10, 7), Background = (Brush)FindResource("ContentBg") };
            b.Click += (_, _) => a();
            body.Children.Add(b);
            return b;
        }
        Wide("", "Replace", () => _ = ReplaceImageAsync());
        Wide("", "Export", () => _ = ExportImageAsync());
        Wide("", "Copy", CopyImage);
        Wide("", "Crop", CropImage);
        var del = Wide("", "Delete", () => ImageOp("Delete", () => ImageEditor.Delete(Document, _imagePage, _image!), keepSelection: false));
        del.Foreground = (Brush)FindResource("Danger");
        body.Children.Add(Ui.Text("Drag the image to move it; drag a corner to resize (hold Shift to stretch).", 11, secondary: true));
        ShowInspector(root);
    }

    private void ImageOp(string what, Action a, bool keepSelection = true)
    {
        try { a(); }
        catch (Exception ex) { Ui.Message($"{what} failed", ex.Message); return; }
        _edit.Invalidate();
        if (!keepSelection || _image == null) { ClearSelection(); return; }
        // Re-select the image at its new place.
        var imgs = ImageEditor.GetImages(Document, _imagePage);
        var again = imgs.FirstOrDefault(i => i.ObjectIndex == _image.ObjectIndex) ?? imgs.OrderBy(i => Math.Abs(i.Bounds.Left - _image.Bounds.Left) + Math.Abs(i.Bounds.Top - _image.Bounds.Top)).FirstOrDefault();
        if (again != null) { _edit.SetSelectedImage(_imagePage, again); SelectImage(_imagePage, again); }
        View.InvalidateOverlay();
    }

    private async Task ReplaceImageAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(Window.GetWindow(this), "Replace image", false, FileFilter.Images);
        if (files.Length == 0) return;
        ImageOp("Replace image", () => ImageEditor.Replace(Document, _imagePage, _image!, File.ReadAllBytes(files[0])));
    }

    private async Task ExportImageAsync()
    {
        var (data, ext) = ImageEditor.Export(Document, _imagePage, _image!);
        var path = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Export image", $"{Document.DisplayName} image{ext}", Document.FilePath != null ? System.IO.Path.GetDirectoryName(Document.FilePath) : null,
            new FileFilter(ext == ".jpg" ? "JPEG image" : ext == ".jp2" ? "JPEG 2000 image" : "PNG image", ext.TrimStart('.')));
        if (path == null) return;
        await File.WriteAllBytesAsync(path, data);
        await AppServices.Finder.NotifyExportedAsync(new[] { path });
        SetStatus("Image exported (original quality)");
    }

    private void CopyImage()
    {
        var (data, _) = ImageEditor.Export(Document, _imagePage, _image!);
        var bmp = WpfBitmaps.FromEncoded(data);
        var dobj = new DataObject();
        dobj.SetImage(bmp);
        dobj.SetData("PNG", new MemoryStream(WpfBitmaps.ToPng(bmp)));
        Clipboard.SetDataObject(dobj, true);
        SetStatus("Image copied");
    }

    private void CropImage()
    {
        var (data, _) = ImageEditor.Export(Document, _imagePage, _image!);
        var rect = CropWindow.Show(WpfBitmaps.FromEncoded(data, 1400));
        if (rect is not { } r) return;
        ImageOp("Crop", () => ImageEditor.Crop(Document, _imagePage, _image!, (float)r.X, (float)r.Y, (float)r.Width, (float)r.Height));
    }

    public void ClearSelection()
    {
        _image = null; _imagePage = -1;
        if (_textEditor == null) CloseInspector();
        View.InvalidateOverlay();
    }

    private void AddTextHere()
    {
        int page = View.CurrentPage;
        var t = Ui.Prompt("Add text", "Text", "", multiline: true);
        if (string.IsNullOrWhiteSpace(t)) return;
        var g = Document.GetGeometry(page);
        var (x, y) = g.ToPdf(72, 100);
        Try("Add text", () => TextEditor.AddText(Document, page, x, y, t!, AppServices.Settings.DefaultFont, (float)AppServices.Settings.DefaultFontSize));
        _edit.Invalidate();
        SetStatus("Text added — click it to edit, drag in Edit mode to move.");
    }

    private async Task AddImageAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(Window.GetWindow(this), "Add image", false, FileFilter.Images);
        if (files.Length == 0) return;
        int page = View.CurrentPage;
        var info = Document.GetPage(page);
        var g = Document.GetGeometry(page);
        var frame = g.ToPdf((float)(info.Width * 0.2), (float)(info.Height * 0.2), (float)(info.Width * 0.6), (float)(info.Height * 0.4));
        Try("Add image", () => ImageEditor.Insert(Document, page, File.ReadAllBytes(files[0]), frame));
        _edit.Invalidate();
    }

    // ------------------------------------------------------------------ forms

    private readonly List<FrameworkElement> _formControls = new();

    private void ClearForms() { foreach (var c in _formControls) EditorLayer.Children.Remove(c); _formControls.Clear(); }

    private void ShowForms()
    {
        ClearForms();
        if (!Document.HasForms) return;
        var vp = View.Viewport;
        foreach (var page in View.Layout?.PagesIn(vp) ?? Enumerable.Empty<int>())
        {
            var g = Document.GetGeometry(page);
            foreach (var f in FormFiller.GetFields(Document, page))
            {
                if (f.ReadOnly) continue;
                var (x, y, w, h) = g.ToDisplay(f.Rect);
                FrameworkElement? c = f.Type switch
                {
                    Core.Pdfium.Native.FormFieldTextField => new TextBox { Text = f.Value, AcceptsReturn = f.Multiline, TextWrapping = f.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, Padding = new Thickness(2, 0, 2, 0), Background = new SolidColorBrush(Color.FromArgb(40, 10, 132, 255)), BorderThickness = new Thickness(1), ToolTip = f.Name },
                    Core.Pdfium.Native.FormFieldCheckBox or Core.Pdfium.Native.FormFieldRadioButton => new Border { Background = new SolidColorBrush(Color.FromArgb(30, 10, 132, 255)), Cursor = Cursors.Hand, ToolTip = f.Name },
                    Core.Pdfium.Native.FormFieldComboBox or Core.Pdfium.Native.FormFieldListBox => new ComboBox { ItemsSource = f.Options, SelectedIndex = f.SelectedIndex, ToolTip = f.Name },
                    _ => null,
                };
                if (c == null) continue;
                var field = f; int pg = page;
                c.Tag = (page, new Rect(x, y, w, h));
                switch (c)
                {
                    case TextBox tb: tb.LostKeyboardFocus += (_, _) => { if (tb.Text != field.Value) { FormFiller.SetText(Document, pg, field, tb.Text); } }; break;
                    case Border bd: bd.MouseLeftButtonUp += (_, _) => FormFiller.Click(Document, pg, field); break;
                    case ComboBox cb: cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) FormFiller.Select(Document, pg, field, cb.SelectedIndex); }; break;
                }
                _formControls.Add(c);
                EditorLayer.Children.Add(c);
            }
        }
        PositionEditors();
        View.ViewChanged -= OnViewChangedForms;
        View.ViewChanged += OnViewChangedForms;
    }

    private int _formsFirstPage = -1;
    private void OnViewChangedForms(object? s, EventArgs e)
    {
        if (Tab.Mode != DocumentMode.Forms) { View.ViewChanged -= OnViewChangedForms; return; }
        int first = View.Layout?.PagesIn(View.Viewport).FirstOrDefault() ?? -1;
        if (first != _formsFirstPage) { _formsFirstPage = first; ShowForms(); }
    }

    // ------------------------------------------------------------------ signatures & stamps

    private void CreateSignature()
    {
        var png = SignatureWindow.Show();
        if (png == null) return;
        SignatureStore.Add(png);
        _pendingStamp = png;
        BuildSubToolbar();
        SetStatus("Click on the page where the signature should go.");
    }

    private void PickStamp()
    {
        var m = new ContextMenu();
        foreach (var (text, color) in new[] { ("APPROVED", "#2E7D32"), ("DRAFT", "#5856D6"), ("CONFIDENTIAL", "#C62828"), ("FINAL", "#0A84FF"), ("RECEIVED", "#6D4C41"), ("NOT APPROVED", "#C62828") })
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => { _pendingStamp = StampRenderer.Render(text, (Color)ColorConverter.ConvertFromString(color)); _annotate.Kind = AnnotationTool.Stamp; View.Tool = _annotate; SetStatus("Click on the page to place the stamp."); };
            m.Items.Add(mi);
        }
        var img = new MenuItem { Header = "Image…" };
        img.Click += async (_, _) =>
        {
            var f = await AppServices.Dialogs.OpenAsync(Window.GetWindow(this), "Stamp image", false, FileFilter.Images);
            if (f.Length > 0) { _pendingStamp = File.ReadAllBytes(f[0]); _annotate.Kind = AnnotationTool.Stamp; View.Tool = _annotate; }
        };
        m.Items.Add(img);
        m.IsOpen = true;
    }

    // ------------------------------------------------------------------ redaction

    private void SearchAndMark()
    {
        var q = Ui.Prompt("Search & mark for redaction", "Text to find (every occurrence in the document is marked)");
        if (string.IsNullOrWhiteSpace(q)) return;
        int n = 0;
        for (int p = 0; p < Document.PageCount; p++)
            foreach (var h in Document.Search(p, q!))
                foreach (var r in h.Rects) { if (!_redact.Marks.TryGetValue(p, out var l)) _redact.Marks[p] = l = new(); l.Add(r.Inflate(0.6f)); n++; }
        View.Tool = _redact;
        View.InvalidateOverlay();
        SetStatus($"{n} area(s) marked. Review them, then Apply redactions.");
    }

    // ------------------------------------------------------------------ form creation

    private Core.Editing.NewFormField? ConfigureNewField(Core.Editing.NewFieldKind kind, int page, RectF rect)
    {
        int n = _fields.Pending.Count + (Document.HasForms ? 100 : 0) + 1;
        switch (kind)
        {
            case Core.Editing.NewFieldKind.Radio:
            {
                var lastGroup = _fields.Pending.LastOrDefault(f => f.Kind == Core.Editing.NewFieldKind.Radio)?.Group ?? "Choice";
                var f = new FormDialog("Radio button", "Buttons with the same group name are exclusive.", "Add");
                f.TextField("group", "Group", lastGroup);
                f.TextField("value", "This option", "Option " + (_fields.Pending.Count(x => x.Group == lastGroup) + 1));
                if (!f.Show()) return null;
                return new Core.Editing.NewFormField { Kind = kind, PageIndex = page, Rect = rect, Group = f.Str("group"), Value = f.Str("value"), Name = f.Str("group") };
            }
            case Core.Editing.NewFieldKind.Dropdown:
            {
                var f = new FormDialog("Drop-down", null, "Add");
                f.TextField("name", "Name", "Choice " + n);
                f.TextField("options", "Options (one per line)", "Option 1\nOption 2\nOption 3", multiline: true);
                if (!f.Show()) return null;
                var opts = f.Str("options").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return new Core.Editing.NewFormField { Kind = kind, PageIndex = page, Rect = rect, Name = f.Str("name"), Options = opts };
            }
            default:
            {
                var name = Ui.Prompt(kind == Core.Editing.NewFieldKind.CheckBox ? "Check box" : "Text field", "Field name", (kind == Core.Editing.NewFieldKind.CheckBox ? "Check box " : "Field ") + n);
                if (name == null) return null;
                return new Core.Editing.NewFormField { Kind = kind, PageIndex = page, Rect = rect, Name = name, Multiline = kind == Core.Editing.NewFieldKind.Text && rect.Height > 40 };
            }
        }
    }

    private async void DetectFormFields()
    {
        SetStatus("Looking for form fields…");
        int pages = Math.Min(Document.PageCount, 200);
        var found = await Task.Run(() =>
        {
            var list = new List<Core.Editing.NewFormField>();
            for (int p = 0; p < pages; p++) { try { list.AddRange(Core.Editing.FormFieldDetector.Detect(Document, p)); } catch { } }
            return list;
        });
        foreach (var f in found.Where(f => !_fields.Pending.Any(x => x.PageIndex == f.PageIndex && Math.Abs(x.Rect.Left - f.Rect.Left) < 2 && Math.Abs(x.Rect.Bottom - f.Rect.Bottom) < 2))) _fields.Pending.Add(f);
        View.Tool = _fields;
        View.InvalidateOverlay();
        BuildSubToolbar();
        SetStatus(found.Count == 0 ? "No fields detected. Use Text field / Check box to add them." : $"{found.Count} field(s) detected from lines and boxes — check them (Backspace removes the last), then Create fillable PDF.");
    }

    private async Task CreateFillableAsync()
    {
        var fields = _fields.Pending.ToList();
        if (fields.Count == 0) return;
        var target = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Save fillable PDF", Document.DisplayName + " (fillable).pdf", DefaultFolder, FileFilter.Pdf);
        if (target == null) return;
        var doc = Document;
        try
        {
            await Task.Run(() =>
            {
                string src = doc.FilePath != null && !doc.IsDirty ? doc.FilePath : Path.Combine(Path.GetTempPath(), "pdfstudio-form-" + Guid.NewGuid().ToString("N") + ".pdf");
                if (src != doc.FilePath) doc.Save(src, new SaveOptions { BecomeDocumentPath = false });
                var dst = src.Equals(target, StringComparison.OrdinalIgnoreCase) ? target + ".new" : target;
                Core.Editing.FormBuilder.AddFields(src, dst, fields, doc.Password);
                if (dst != target) File.Move(dst, target, true);
            });
            _fields.Pending.Clear();
            BuildSubToolbar();
            await AppServices.Finder.NotifyExportedAsync(new[] { target });
            await _main.OpenFilesAsync(new[] { target });
            _main.CurrentView?.SetMode(DocumentMode.Forms);
            _main.ShowToast($"{fields.Count} interactive field(s) created");
        }
        catch (Exception ex) { Ui.Error("Create form", ex); }
    }

    /// <summary>Set after redacting: the next Save offers a separate redacted copy (default) instead of replacing the original.</summary>
    internal bool RedactedSinceSave { get; set; }

    private void ApplyRedactions()
    {
        if (_redact.Marks.Count == 0) { SetStatus("Mark areas first (drag on the page, or Search & mark)."); return; }
        if (!Ui.Confirm("Apply redactions?", $"Content under {_redact.Marks.Sum(m => m.Value.Count)} marked area(s) on {_redact.Marks.Count} page(s) will be removed from the document permanently once you save.\n\nYou can still undo before saving.", "Apply")) return;
        var warnings = new List<string>();
        foreach (var (page, rects) in _redact.Marks.ToList())
        {
            var r = Redactor.Redact(Document, page, rects);
            if (!r.Verified && r.Warning != null) warnings.Add($"Page {page + 1}: {r.Warning}");
        }
        _redact.Marks.Clear();
        RedactedSinceSave = true;
        View.InvalidateOverlay();
        if (warnings.Count > 0) Ui.Message("Check these pages", string.Join("\n", warnings));
        else SetStatus("Redactions applied and verified — save to make them permanent in the file.");
    }

    private void FlattenRedact()
    {
        int page = View.CurrentPage;
        _redact.Marks.TryGetValue(page, out var rects);
        if (!Ui.Confirm("Redact by flattening page?", $"Page {page + 1} becomes a single image with the marked areas blacked out. Nothing on this page will remain as text.", "Flatten")) return;
        Redactor.RedactByFlattening(Document, page, rects ?? new List<RectF>());
        RedactedSinceSave = true;
        _redact.Marks.Remove(page);
        View.InvalidateOverlay();
    }
}

/// <summary>Saved signatures (PNG files in %APPDATA%; never uploaded).</summary>
/// <summary>
/// Saved signatures for reuse: encrypted with Windows DPAPI for the current user (readable only by this Windows account
/// on this PC), stored under %APPDATA%\PDF Studio\Signatures, never uploaded. Older plain PNGs are migrated on first use.
/// </summary>
public static class SignatureStore
{
    private static readonly byte[] Entropy = System.Text.Encoding.UTF8.GetBytes("PDFStudio.Signature.v1");
    private static string Folder { get { var d = System.IO.Path.Combine(Core.Services.AppSettings.AppDataFolder, "Signatures"); Directory.CreateDirectory(d); return d; } }

    public static IEnumerable<byte[]> All()
    {
        Migrate();
        foreach (var f in Directory.EnumerateFiles(Folder, "*.sig").OrderByDescending(File.GetLastWriteTime).Take(6))
        {
            byte[]? png = null;
            try { png = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser); } catch { }
            if (png != null) yield return png;
        }
    }

    public static void Add(byte[] png)
        => File.WriteAllBytes(System.IO.Path.Combine(Folder, DateTime.Now.Ticks + ".sig"), System.Security.Cryptography.ProtectedData.Protect(png, Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    public static void Delete(byte[] png)
    {
        foreach (var f in Directory.EnumerateFiles(Folder, "*.sig"))
        {
            try
            {
                var data = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                if (data.AsSpan().SequenceEqual(png)) { File.Delete(f); return; }
            }
            catch { }
        }
    }

    private static void Migrate()
    {
        foreach (var f in Directory.EnumerateFiles(Folder, "*.png").ToList())
        {
            try { Add(File.ReadAllBytes(f)); File.SetLastWriteTime(Directory.EnumerateFiles(Folder, "*.sig").OrderByDescending(File.GetCreationTime).First(), File.GetLastWriteTime(f)); File.Delete(f); } catch { }
        }
    }
}

/// <summary>Renders a rubber-stamp style image (transparent PNG).</summary>
public static class StampRenderer
{
    public static byte[] Render(string text, Color color)
    {
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), 72, new SolidColorBrush(color), 1);
        int w = (int)ft.Width + 80, h = (int)ft.Height + 50;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(color), 10), new Rect(8, 8, w - 16, h - 16), 18, 18);
            dc.DrawText(ft, new Point(40, 25));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return WpfBitmaps.ToPng(rtb);
    }
}

/// <summary>Draw / type / import a signature. Returns a transparent PNG.</summary>
public static class SignatureWindow
{
    public static byte[]? Show()
    {
        var w = Ui.MakeWindow("Create signature", 620);
        byte[]? result = null;
        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(Ui.Text("Create signature", 17, true));
        var tabs = new TabControl { Margin = new Thickness(0, 12, 0, 12), Height = 240 };
        var ink = new InkCanvas { Background = Brushes.White, Height = 190 };
        ink.DefaultDrawingAttributes = new DrawingAttributes { Color = Color.FromRgb(20, 30, 90), Width = 3, Height = 3, FitToCurve = true };
        var drawTab = new TabItem { Header = "Draw", Content = new Border { BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(1), Child = ink } };
        var typed = new TextBox { FontSize = 44, FontFamily = new FontFamily("Segoe Script, Ink Free, Segoe UI"), Text = Environment.UserName, Height = 90, VerticalContentAlignment = VerticalAlignment.Center };
        var typeTab = new TabItem { Header = "Type", Content = new StackPanel { Children = { Ui.Text("Type your name:", 12, secondary: true), typed } } };
        byte[]? imported = null;
        var importBtn = new Button { Content = "Choose image…", HorizontalAlignment = HorizontalAlignment.Left };
        var importPreview = new Image { Height = 140 };
        importBtn.Click += async (_, _) => { var f = await AppServices.Dialogs.OpenAsync(w, "Signature image", false, FileFilter.Images); if (f.Length > 0) { imported = File.ReadAllBytes(f[0]); importPreview.Source = WpfBitmaps.FromEncoded(imported, 600); } };
        var imgTab = new TabItem { Header = "Image", Content = new StackPanel { Children = { importBtn, importPreview } } };
        tabs.Items.Add(drawTab); tabs.Items.Add(typeTab); tabs.Items.Add(imgTab);
        root.Children.Add(tabs);
        root.Children.Add(Ui.Text("Signatures are stored only on this PC.", 11.5, secondary: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var clear = Ui.Btn("Clear"); clear.Click += (_, _) => ink.Strokes.Clear();
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        var ok = Ui.Btn("Use signature", true, true);
        ok.Click += (_, _) =>
        {
            if (tabs.SelectedItem == drawTab && ink.Strokes.Count > 0)
            {
                var b = ink.Strokes.GetBounds();
                b.Inflate(6, 6);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen()) { dc.PushTransform(new TranslateTransform(-b.X, -b.Y)); ink.Strokes.Draw(dc); }
                var rtb = new RenderTargetBitmap((int)(b.Width * 2), (int)(b.Height * 2), 192, 192, PixelFormats.Pbgra32);
                rtb.Render(dv);
                result = WpfBitmaps.ToPng(rtb);
            }
            else if (tabs.SelectedItem == typeTab && typed.Text.Trim().Length > 0)
            {
                var ft = new FormattedText(typed.Text.Trim(), System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(typed.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 96, new SolidColorBrush(Color.FromRgb(20, 30, 90)), 1);
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen()) dc.DrawText(ft, new Point(10, 5));
                var rtb = new RenderTargetBitmap((int)ft.Width + 20, (int)ft.Height + 10, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                result = WpfBitmaps.ToPng(rtb);
            }
            else if (tabs.SelectedItem == imgTab && imported != null) result = imported;
            if (result != null) w.Close();
        };
        row.Children.Add(clear); row.Children.Add(cancel); row.Children.Add(ok);
        root.Children.Add(row);
        w.Content = root;
        w.ShowDialog();
        return result;
    }
}

/// <summary>Crop rectangle picker over an image preview. Returns fractions (x, y, w, h) with origin top-left.</summary>
public static class CropWindow
{
    public static Rect? Show(BitmapSource image)
    {
        var w = Ui.MakeWindow("Crop image", 720, resizable: true);
        Rect? result = null;
        var root = new DockPanel { Margin = new Thickness(18) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(row, Dock.Bottom);
        root.Children.Add(row);
        var hint = Ui.Text("Drag on the image to choose the area to keep. The pixels outside are removed.", 12, secondary: true);
        DockPanel.SetDock(hint, Dock.Top);
        root.Children.Add(hint);
        double maxW = 660, maxH = SystemParameters.WorkArea.Height * 0.6;
        double s = Math.Min(maxW / image.PixelWidth, maxH / image.PixelHeight);
        var canvas = new Canvas { Width = image.PixelWidth * s, Height = image.PixelHeight * s, Margin = new Thickness(0, 10, 0, 0), Background = Brushes.Black };
        canvas.Children.Add(new Image { Source = image, Width = canvas.Width, Height = canvas.Height });
        var sel = new System.Windows.Shapes.Rectangle { Stroke = Brushes.DodgerBlue, StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(40, 30, 144, 255)), Width = canvas.Width, Height = canvas.Height };
        canvas.Children.Add(sel);
        Point start = default; bool drag = false;
        canvas.MouseLeftButtonDown += (_, e) => { start = e.GetPosition(canvas); drag = true; canvas.CaptureMouse(); };
        canvas.MouseMove += (_, e) =>
        {
            if (!drag) return;
            var p = e.GetPosition(canvas);
            double x = Math.Clamp(Math.Min(p.X, start.X), 0, canvas.Width), y = Math.Clamp(Math.Min(p.Y, start.Y), 0, canvas.Height);
            Canvas.SetLeft(sel, x); Canvas.SetTop(sel, y);
            sel.Width = Math.Min(canvas.Width - x, Math.Abs(p.X - start.X)); sel.Height = Math.Min(canvas.Height - y, Math.Abs(p.Y - start.Y));
        };
        canvas.MouseLeftButtonUp += (_, _) => { drag = false; canvas.ReleaseMouseCapture(); };
        root.Children.Add(new Viewbox { Child = canvas, StretchDirection = StretchDirection.DownOnly });
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        var ok = Ui.Btn("Crop", true, true);
        ok.Click += (_, _) =>
        {
            double x = Canvas.GetLeft(sel), y = Canvas.GetTop(sel);
            if (double.IsNaN(x)) x = 0; if (double.IsNaN(y)) y = 0;
            if (sel.Width > 4 && sel.Height > 4) result = new Rect(x / canvas.Width, y / canvas.Height, sel.Width / canvas.Width, sel.Height / canvas.Height);
            w.Close();
        };
        row.Children.Add(cancel); row.Children.Add(ok);
        w.Content = root;
        w.ShowDialog();
        return result;
    }
}
