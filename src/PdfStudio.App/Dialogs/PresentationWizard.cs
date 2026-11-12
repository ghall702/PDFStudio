using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PdfStudio.Core.AI;
using PdfStudio.Core.Presentation;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;

namespace PdfStudio;

/// <summary>Ask Copilot ▸ Generate Presentation.</summary>
public sealed class PresentationWizard : Window
{
    public static void Show(Window owner, DocumentTab tab, DocumentIndex index) => new PresentationWizard(owner, tab, index).Show();

    private readonly DocumentTab _tab;
    private readonly DocumentIndex _index;
    private readonly PresentationGenerator _gen;
    private readonly ContentControl _body = new();
    private readonly TextBlock _stepTitle = new() { FontSize = 20, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _stepHint = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontSize = 12.5 };
    private readonly Button _back, _next;
    private readonly TextBlock _progress = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private int _step;
    private CancellationTokenSource? _cts;

    // Choices
    private string _purpose = "Training presentation", _description = "", _audience = "Teachers";
    private int _slides = 10;
    private string _density = AppServices.Settings.DefaultTextDensity, _tone = "Professional";
    private bool _wide = AppServices.Settings.DefaultSlideFormat != "4:3";
    private NotesMode _notes = Enum.TryParse<NotesMode>(AppServices.Settings.DefaultSpeakerNotes.Replace(" ", ""), true, out var nm) ? nm : NotesMode.Brief;
    private StructureMode _structure = StructureMode.SummariseAndReorganise;
    private string _selectedPages = "", _custom = "";
    private ReferenceMode _refs = ReferenceMode.SourcePageReferences;
    private DesignSpec _design = TemplateLibrary.Get(AppServices.Settings.DefaultTemplate);
    private ImportedTemplate? _template;
    private ImageMode _images = ImageMode.SourceImages;
    private string _imageStyle = AppServices.Settings.ImageStyle;
    private int _maxAiImages = 4;
    private DeckOutline? _outline;
    private List<SlideContent>? _content;

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    private PresentationWizard(Window owner, DocumentTab tab, DocumentIndex index)
    {
        _tab = tab; _index = index;
        _gen = new PresentationGenerator(AppServices.Ai, AppServices.Ledger)
        {
            Model = AppServices.Settings.DefaultModel ?? "gpt-5.5", Models = AppServices.Models, ReasoningEffort = AppServices.Settings.ReasoningEffort,
            ImageModel = AppServices.Settings.ImageModel ?? AppServices.ImageModels.FirstOrDefault(),
        };
        Owner = owner;
        Title = "Generate Presentation — " + tab.Document.DisplayName;
        Background = R("PanelBg");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(1180, wa.Width - 40); Height = Math.Min(820, wa.Height - 40);
        MinWidth = 560; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _stepTitle.Foreground = R("TextPrimary"); _stepHint.Foreground = R("TextSecondary"); _progress.Foreground = R("TextSecondary");
        var root = new DockPanel();
        var head = new StackPanel { Margin = new Thickness(28, 20, 28, 8) };
        head.Children.Add(_stepTitle); head.Children.Add(_stepHint);
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);
        var foot = new DockPanel { Margin = new Thickness(28, 10, 28, 18) };
        _back = Ui.Btn("Back"); _back.Margin = new Thickness(0);
        _next = Ui.Btn("Next", true, true);
        var cancel = Ui.Btn("Cancel", isCancel: true);
        cancel.Click += (_, _) => { _cts?.Cancel(); Close(); };
        _back.Click += (_, _) => Go(_step - 1);
        _next.Click += async (_, _) => await NextAsync();
        DockPanel.SetDock(_back, Dock.Left);
        DockPanel.SetDock(_next, Dock.Right); DockPanel.SetDock(cancel, Dock.Right);
        foot.Children.Add(_back); foot.Children.Add(_next); foot.Children.Add(cancel);
        foot.Children.Add(_progress);
        _progress.Margin = new Thickness(14, 0, 14, 0);
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);
        root.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(28, 8, 28, 8), Child = _body }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkTitleBar(this, ThemeService.IsDark);
        Closed += (_, _) => _cts?.Cancel();
        Go(0);
    }

    private static readonly string[] Steps = { "Purpose", "Audience", "Length & content", "Design", "Images", "Outline", "Slides", "Export" };

    private void Go(int step)
    {
        _step = Math.Clamp(step, 0, Steps.Length - 1);
        _back.IsEnabled = _step > 0 && _cts == null;
        _next.Content = _step switch { 4 => "Create outline", 5 => "Generate slides", 6 => "Review & export", 7 => "Export to PowerPoint", _ => "Next" };
        _progress.Text = $"Step {_step + 1} of {Steps.Length} · {Steps[_step]}";
        _body.Content = _step switch { 0 => PurposeStep(), 1 => AudienceStep(), 2 => LengthStep(), 3 => DesignStep(), 4 => ImagesStep(), 5 => OutlineStep(), 6 => SlidesStep(), _ => ExportStep() };
    }

    private async Task NextAsync()
    {
        if (_cts != null) return;
        try
        {
            switch (_step)
            {
                case 4: await BusyAsync("Reading the document and drafting an outline…", CreateOutlineAsync); break;
                case 5: ReadOutlineEdits(); await BusyAsync("Writing slides…", GenerateSlidesAsync); break;
                case 7: await ExportAsync(); return;
                default: Go(_step + 1); return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Ui.Error("Presentation", ex is AggregateException ae ? ae.GetBaseException() : ex); }
    }

    private async Task BusyAsync(string text, Func<CancellationToken, Task> work)
    {
        _cts = new CancellationTokenSource();
        _next.IsEnabled = false; _back.IsEnabled = false;
        var old = _body.Content;
        var sp = new StackPanel { Margin = new Thickness(0, 60, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        var status = new TextBlock { Text = text, FontSize = 14, Foreground = R("TextPrimary"), HorizontalAlignment = HorizontalAlignment.Center };
        sp.Children.Add(status);
        sp.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 320, Height = 4, Margin = new Thickness(0, 14, 0, 14) });
        var stop = new Button { Content = "Stop", HorizontalAlignment = HorizontalAlignment.Center };
        stop.Click += (_, _) => _cts?.Cancel();
        sp.Children.Add(stop);
        _body.Content = sp;
        _busyStatus = status;
        try { await work(_cts.Token); }
        catch { _body.Content = old; throw; }
        finally { _cts = null; _next.IsEnabled = true; _back.IsEnabled = true; _busyStatus = null; }
    }
    private TextBlock? _busyStatus;
    private void Status(string s) => Dispatcher.BeginInvoke(() => { if (_busyStatus != null) _busyStatus.Text = s; });

    private PresentationOptions Options() => new()
    {
        Purpose = _purpose, Description = _description, Audience = _audience, SlideCount = _slides, TextDensity = _density, Tone = _tone, Widescreen = _wide, Notes = _notes,
        Structure = _structure, SelectedPages = _structure == StructureMode.SelectedSections && _selectedPages.Length > 0 ? Core.Tools.PageRange.Parse(_selectedPages, _tab.Document.PageCount) : null,
        CustomInstructions = _custom, References = _refs, Images = _images, ImageStyle = _imageStyle, MaxAiImages = _maxAiImages, ImageQuality = AppServices.Settings.ImageQuality,
    };

    // ------------------------------------------------------------------ simple steps

    private void SetHead(string title, string hint) { _stepTitle.Text = title; _stepHint.Text = hint; }

    private FrameworkElement ChoiceCards(IEnumerable<string> options, string selected, Action<string> pick, string? customLabel = null, Action<string>? customChanged = null, string customText = "")
    {
        var sp = new StackPanel();
        var wp = new WrapPanel();
        var group = Guid.NewGuid().ToString("N");
        foreach (var o in options)
        {
            var rb = new RadioButton { GroupName = group, Content = new TextBlock { Text = o, TextWrapping = TextWrapping.Wrap, Width = 190, FontSize = 13.5 }, IsChecked = o == selected, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(6) };
            rb.Template = CardTemplate();
            rb.Checked += (_, _) => pick(o);
            wp.Children.Add(rb);
        }
        sp.Children.Add(wp);
        if (customLabel != null)
        {
            sp.Children.Add(new TextBlock { Text = customLabel, Margin = new Thickness(0, 12, 0, 6), FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
            var tb = new TextBox { Text = customText, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left, Width = 760 };
            tb.TextChanged += (_, _) => customChanged?.Invoke(tb.Text);
            sp.Children.Add(tb);
        }
        return sp;
    }

    private static ControlTemplate CardTemplate() => (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='RadioButton'>" +
        "<Border x:Name='B' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' CornerRadius='10' Padding='14,12' Background='{DynamicResource CardBg}' BorderBrush='Transparent' BorderThickness='2' Cursor='Hand'>" +
        "<ContentPresenter TextElement.Foreground='{DynamicResource TextPrimary}'/></Border>" +
        "<ControlTemplate.Triggers><Trigger Property='IsChecked' Value='True'><Setter TargetName='B' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger>" +
        "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource CardHover}'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");

    private FrameworkElement PurposeStep()
    {
        SetHead("What would you like to create?", "Choose a purpose, and describe it in your own words if you like.");
        return ChoiceCards(new[] { "Business presentation", "Educational lesson", "Training presentation", "Academic presentation", "Report", "Project update", "Conference presentation", "Creative presentation", "Custom" },
            _purpose, v => _purpose = v, "Description (optional)", v => _description = v, _description);
    }

    private FrameworkElement AudienceStep()
    {
        SetHead("Who is the presentation for?", "Language, complexity, tone and design adapt to the audience.");
        return ChoiceCards(new[] { "Primary school pupils", "Secondary school pupils", "Teachers", "Parents", "Business professionals", "University students", "General audience", "Custom" },
            _audience, v => _audience = v, "Or describe the audience", v => { if (v.Trim().Length > 0) _audience = v; }, "");
    }

    private FrameworkElement LengthStep()
    {
        SetHead("Length and content", "The AI spreads the content across the slides you ask for — it won't cram slides.");
        var f = new StackPanel();
        void Row(string label, FrameworkElement c) { f.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6), Foreground = R("TextPrimary") }); f.Children.Add(c); }
        ComboBox Combo<T>(IEnumerable<T> items, T sel, Action<T> set, Func<T, string>? text = null)
        {
            var cb = new ComboBox { Width = 280, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var i in items) cb.Items.Add(new ComboBoxItem { Content = text?.Invoke(i) ?? i!.ToString(), Tag = i });
            cb.SelectedIndex = items.ToList().IndexOf(sel);
            cb.SelectionChanged += (_, _) => set((T)((ComboBoxItem)cb.SelectedItem).Tag!);
            return cb;
        }
        var count = new StackPanel { Orientation = Orientation.Horizontal };
        var countBox = Combo(new[] { 5, 10, 15, 20, 30 }, new[] { 5, 10, 15, 20, 30 }.Contains(_slides) ? _slides : 10, v => _slides = v, v => $"{v} slides");
        var customCount = new TextBox { Width = 60, Margin = new Thickness(10, 0, 0, 0), ToolTip = "Custom number", Text = new[] { 5, 10, 15, 20, 30 }.Contains(_slides) ? "" : _slides.ToString() };
        customCount.TextChanged += (_, _) => { if (int.TryParse(customCount.Text, out var n) && n is >= 3 and <= 80) _slides = n; };
        count.Children.Add(countBox); count.Children.Add(customCount); count.Children.Add(new TextBlock { Text = " or custom", VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextSecondary") });
        Row("Slides", count);
        Row("Text density", Combo(new[] { "Minimal", "Balanced", "Detailed" }, _density, v => _density = v));
        Row("Tone", Combo(new[] { "Professional", "Friendly", "Academic", "Engaging", "Simple" }, _tone, v => _tone = v));
        Row("Slide format", Combo(new[] { true, false }, _wide, v => _wide = v, v => v ? "16:9 widescreen" : "4:3 standard"));
        Row("Speaker notes", Combo(Enum.GetValues<NotesMode>(), _notes, v => _notes = v, v => v switch { NotesMode.None => "None", NotesMode.Brief => "Brief notes", NotesMode.Detailed => "Detailed notes", _ => "Full presentation script" }));
        Row("Structure", Combo(Enum.GetValues<StructureMode>(), _structure, v => _structure = v, v => v switch { StructureMode.FollowOriginal => "Follow the original PDF", StructureMode.SelectedSections => "Focus on selected pages", StructureMode.Custom => "Follow my instructions", _ => "Summarise and reorganise" }));
        var pages = new TextBox { Text = _selectedPages, Width = 280, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "e.g. 3-12, 20" };
        pages.TextChanged += (_, _) => _selectedPages = pages.Text;
        Row("Pages (for “Focus on selected pages”)", pages);
        var custom = new TextBox { Text = _custom, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, Width = 600, HorizontalAlignment = HorizontalAlignment.Left };
        custom.TextChanged += (_, _) => _custom = custom.Text;
        Row("Extra instructions (optional)", custom);
        Row("Source references", Combo(Enum.GetValues<ReferenceMode>(), _refs, v => _refs = v, v => v switch { ReferenceMode.None => "None", ReferenceMode.FinalReferencesSlide => "Final references slide", ReferenceMode.SpeakerNoteReferences => "In speaker notes", _ => "Source pages on slides" }));
        return f;
    }

    // ------------------------------------------------------------------ design

    private static SlideContent SampleTitle(string t) => new() { Layout = SlideLayouts.Title, Title = t, Subtitle = "A sample subtitle" };
    private static SlideContent SampleBody() => new() { Layout = SlideLayouts.Bullets, Title = "Key ideas", Bullets = { "Clear structure", "Readable text", "Consistent design" } };

    private Image Preview(DesignSpec d, SlideContent c, int px)
    {
        var comp = new SlideComposer(d, _wide ? 960 : 720, 540);
        var png = SlideRenderer.RenderPng(comp.Compose(c, 1, 2), px);
        return new Image { Source = WpfBitmaps.FromEncoded(png), Width = px, Stretch = Stretch.Uniform };
    }

    private FrameworkElement DesignStep()
    {
        SetHead("Choose a design", "Each template has its own palette, typography and layout system. Or describe a style and let AI design one — or use your own PowerPoint template.");
        var root = new StackPanel();
        // Current design preview + adjustments
        var current = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        void RefreshCurrent()
        {
            current.Children.Clear();
            if (_template != null)
            {
                current.Children.Add(new TextBlock { Text = $"Using your template: {_template.Name} ({_template.Layouts.Count} layouts). {string.Join(" ", _template.Warnings)}", TextWrapping = TextWrapping.Wrap, Width = 700, Foreground = R("TextPrimary") });
                return;
            }
            current.Children.Add(new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = Preview(_design, SampleTitle(_tab.Document.DisplayName), 320), Margin = new Thickness(0, 0, 10, 0) });
            current.Children.Add(new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = Preview(_design, SampleBody(), 320) });
        }
        RefreshCurrent();
        root.Children.Add(new TextBlock { Text = "Selected: " + _design.Name, FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary"), Margin = new Thickness(0, 0, 0, 8) }.Also(t => { }));
        root.Children.Add(current);
        var tweaks = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        void Tweak(string text, Func<DesignSpec, DesignSpec> f) { var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) }; b.Click += (_, _) => { _design = f(_design); _template = null; RefreshCurrent(); }; tweaks.Children.Add(b); }
        Tweak("More colourful", TemplateLibrary.MoreColourful);
        Tweak("More minimal", TemplateLibrary.MoreMinimal);
        Tweak("More professional", TemplateLibrary.MoreProfessional);
        Tweak("More playful", TemplateLibrary.MorePlayful);
        var colorsBtn = new Button { Content = "Change colours…", Margin = new Thickness(0, 0, 8, 8) };
        colorsBtn.Click += (_, _) =>
        {
            var f = new FormDialog("Colours", "Hex colours, e.g. #0B2545", "Apply");
            f.TextField("primary", "Primary", _design.Primary.ToString()); f.TextField("secondary", "Secondary", _design.Secondary.ToString()); f.TextField("accent", "Accent", _design.Accent.ToString());
            f.TextField("bg", "Background", _design.Background.ToString()); f.TextField("text", "Text", _design.Text.ToString()); f.TextField("feature", "Title-slide background", _design.FeatureBackground.ToString());
            if (!f.Show()) return;
            try { _design = PresentationGenerator.EnsureContrast(_design with { Primary = Rgb.Parse(f.Str("primary")), Secondary = Rgb.Parse(f.Str("secondary")), Accent = Rgb.Parse(f.Str("accent")), Background = Rgb.Parse(f.Str("bg")), Text = Rgb.Parse(f.Str("text")), FeatureBackground = Rgb.Parse(f.Str("feature")), ChartColors = new() }); RefreshCurrent(); }
            catch { Ui.Info("Colours", "Use hex colours like #1A2B3C."); }
        };
        tweaks.Children.Add(colorsBtn);
        var fontsBtn = new Button { Content = "Change fonts…", Margin = new Thickness(0, 0, 8, 8) };
        fontsBtn.Click += (_, _) =>
        {
            var f = new FormDialog("Fonts", null, "Apply");
            f.Choice("h", "Headings", TemplateLibrary.SafeFonts, _design.HeadingFont); f.Choice("b", "Body", TemplateLibrary.SafeFonts, _design.BodyFont);
            f.Check("caps", "Uppercase headings", _design.HeadingUppercase);
            if (!f.Show()) return;
            _design = _design with { HeadingFont = f.Str("h"), BodyFont = f.Str("b"), HeadingUppercase = f.Bool("caps") }; RefreshCurrent();
        };
        tweaks.Children.Add(fontsBtn);
        var importBtn = new Button { Content = "Use my PowerPoint template…", Margin = new Thickness(0, 0, 8, 8) };
        importBtn.Click += async (_, _) =>
        {
            var files = await AppServices.Dialogs.OpenAsync(this, "PowerPoint template", false, FileFilter.PowerPointTemplates);
            if (files.Length == 0) return;
            try { _template = TemplateImporter.Read(files[0]); _design = _template.Design; RefreshCurrent(); }
            catch (Exception ex) { Ui.Message("Template", "This file couldn't be used as a template: " + ex.Message); }
        };
        tweaks.Children.Add(importBtn);
        root.Children.Add(tweaks);

        // AI design
        root.Children.Add(new TextBlock { Text = "Generate a design with AI", Style = (Style)Application.Current.FindResource("H3"), Margin = new Thickness(0, 4, 0, 6) });
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        var prompt = new TextBox { Text = "", ToolTip = "e.g. “Modern pastel colours with clean typography” or “An elegant navy and gold business presentation”" };
        var gen = new Button { Content = "Generate design", Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(gen, Dock.Right);
        row.Children.Add(gen); row.Children.Add(prompt);
        gen.Click += async (_, _) =>
        {
            if (prompt.Text.Trim().Length < 3) return;
            gen.IsEnabled = false; gen.Content = "Designing…";
            try { _design = await _gen.DesignAsync(prompt.Text.Trim()); _template = null; RefreshCurrent(); }
            catch (Exception ex) { Ui.Error("AI design", ex); }
            finally { gen.IsEnabled = true; gen.Content = "Regenerate"; }
        };
        root.Children.Add(row);

        // Gallery
        foreach (var cat in TemplateLibrary.Categories)
        {
            root.Children.Add(new TextBlock { Text = cat, Style = (Style)Application.Current.FindResource("H3"), Margin = new Thickness(0, 10, 0, 8) });
            var wp = new WrapPanel();
            foreach (var t in TemplateLibrary.All.Where(t => t.Category == cat))
            {
                var tile = new StackPanel { Margin = new Thickness(0, 0, 14, 14), Width = 250 };
                var btn = new Button { Padding = new Thickness(0), BorderThickness = new Thickness(_design.Id == t.Id ? 3 : 1), BorderBrush = _design.Id == t.Id ? R("Accent") : R("Separator"), Content = Preview(t, SampleTitle(t.Name), 248), Cursor = System.Windows.Input.Cursors.Hand };
                var tt = t;
                btn.Click += (_, _) => { _design = tt; _template = null; Go(3); };
                tile.Children.Add(btn);
                tile.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0), Foreground = R("TextPrimary") });
                tile.Children.Add(new TextBlock { Text = t.Description, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary") });
                wp.Children.Add(tile);
            }
            root.Children.Add(wp);
        }
        return root;
    }

    // ------------------------------------------------------------------ images

    private FrameworkElement ImagesStep()
    {
        SetHead("Would you like to include images?", "Images from the PDF stay on your PC. Generated images are optional, cost extra, and are made from short generic descriptions — never from your document's images or private details.");
        var sp = new StackPanel();
        sp.Children.Add(ChoiceCards(new[] { "No images", "Use images from the original PDF", "Generate images with AI", "Use both", "Recommend placement for me" },
            _images switch { ImageMode.None => "No images", ImageMode.AiImages => "Generate images with AI", ImageMode.Both => "Use both", ImageMode.Recommend => "Recommend placement for me", _ => "Use images from the original PDF" },
            v => _images = v switch { "No images" => ImageMode.None, "Generate images with AI" => ImageMode.AiImages, "Use both" => ImageMode.Both, "Recommend placement for me" => ImageMode.Recommend, _ => ImageMode.SourceImages }));
        sp.Children.Add(new TextBlock { Text = "Style for generated images", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6), Foreground = R("TextPrimary") });
        var style = new ComboBox { ItemsSource = new[] { "Photorealistic", "Illustration", "Watercolour", "Flat vector style", "Educational diagram", "Minimalist", "Cartoon", "Professional photography", "Flat illustration" }, Width = 280, HorizontalAlignment = HorizontalAlignment.Left, IsEditable = true, Text = _imageStyle };
        style.LostFocus += (_, _) => _imageStyle = style.Text;
        style.SelectionChanged += (_, _) => { if (style.SelectedItem is string s) _imageStyle = s; };
        sp.Children.Add(style);
        sp.Children.Add(new TextBlock { Text = "Maximum generated images", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6), Foreground = R("TextPrimary") });
        var max = new ComboBox { ItemsSource = new[] { 2, 4, 6, 8, 12 }, SelectedItem = _maxAiImages, Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        max.SelectionChanged += (_, _) => _maxAiImages = (int)max.SelectedItem;
        sp.Children.Add(max);
        var price = ModelCatalog.Policy.Prices.TryGetValue("image-" + AppServices.Settings.ImageQuality, out var p) ? p[0] : 0.05;
        sp.Children.Add(Ui.Text($"Image model: {_gen.ImageModel ?? "none available on this account"} · roughly ${price:0.00} per image at “{AppServices.Settings.ImageQuality}” quality (estimate).", 12, secondary: true).Also(t => t.Margin = new Thickness(0, 10, 0, 0)));
        return sp;
    }

    // ------------------------------------------------------------------ outline

    private async Task CreateOutlineAsync(CancellationToken ct)
    {
        var o = Options();
        long chars = _index.TotalChars;
        var est = ModelCatalog.EstimateCost(ModelCatalog.Find(AppServices.Models, _gen.Model), ModelCatalog.EstimateTokens(new string(' ', (int)Math.Min(int.MaxValue, chars))) * 2, 8000 + _slides * 700);
        if (!ToolRunner.ConfirmUpload($"the document text ({_index.PageTexts.Count} pages)", est, _index.PagesWithoutText.Count)) throw new OperationCanceledException();
        var source = await _gen.SourceTextAsync(_index, o, new Progress<string>(Status), ct);
        Status("Drafting the outline…");
        _outline = await _gen.OutlineAsync(source, o, ct);
        _content = null;
        Go(5);
    }

    private readonly List<(OutlineSlide slide, TextBox title, TextBox points, ComboBox layout, TextBox visual)> _outlineEditors = new();

    private FrameworkElement OutlineStep()
    {
        SetHead("Review the outline", "Edit titles and points, change layouts, reorder, add or remove slides. Nothing is designed until you continue.");
        _outlineEditors.Clear();
        var sp = new StackPanel();
        if (_outline == null) { sp.Children.Add(Ui.Text("Go back and create the outline first.", 13, secondary: true)); return sp; }
        var titleBox = new TextBox { Text = _outline.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        titleBox.TextChanged += (_, _) => _outline.Title = titleBox.Text;
        sp.Children.Add(titleBox);
        for (int i = 0; i < _outline.Slides.Count; i++)
        {
            var s = _outline.Slides[i];
            int idx = i;
            var card = new Border { Background = R("CardBg"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 10) };
            var g = new DockPanel();
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            void Tool(string glyph, string tip, Action a) { var b = new Button { Content = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), ToolTip = tip, Padding = new Thickness(7, 3, 7, 3), MinHeight = 0, Margin = new Thickness(4, 0, 0, 0) }; b.Click += (_, _) => { ReadOutlineEdits(); a(); Go(5); }; tools.Children.Add(b); }
            Tool("", "Move up", () => { if (idx > 0) (_outline.Slides[idx - 1], _outline.Slides[idx]) = (_outline.Slides[idx], _outline.Slides[idx - 1]); });
            Tool("", "Move down", () => { if (idx < _outline.Slides.Count - 1) (_outline.Slides[idx + 1], _outline.Slides[idx]) = (_outline.Slides[idx], _outline.Slides[idx + 1]); });
            Tool("", "Add a slide after", () => _outline.Slides.Insert(idx + 1, new OutlineSlide { Title = "New slide", Layout = SlideLayouts.Bullets }));
            Tool("", "Delete", () => _outline.Slides.RemoveAt(idx));
            DockPanel.SetDock(tools, Dock.Right);
            g.Children.Add(tools);
            var fields = new StackPanel();
            var head = new DockPanel();
            head.Children.Add(new TextBlock { Text = $"{idx + 1}", FontWeight = FontWeights.Bold, Width = 26, VerticalAlignment = VerticalAlignment.Center, Foreground = R("Accent") });
            var layout = new ComboBox { Width = 170, Margin = new Thickness(8, 0, 0, 0) };
            foreach (var l in SlideLayouts.All) layout.Items.Add(new ComboBoxItem { Content = SlideLayouts.Describe(l), Tag = l });
            layout.SelectedIndex = Array.IndexOf(SlideLayouts.All, s.Layout);
            DockPanel.SetDock(layout, Dock.Right);
            head.Children.Add(layout);
            var title = new TextBox { Text = s.Title, FontWeight = FontWeights.SemiBold };
            head.Children.Add(title);
            fields.Children.Add(head);
            var points = new TextBox { Text = string.Join("\n", s.KeyPoints), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(26, 6, 0, 0), MinHeight = 50 };
            fields.Children.Add(points);
            var visual = new TextBox { Text = s.Visual, Margin = new Thickness(26, 6, 0, 0), ToolTip = "Suggested image or diagram" };
            fields.Children.Add(visual);
            fields.Children.Add(Ui.Text($"Source pages: {(s.SourcePages.Count > 0 ? string.Join(", ", s.SourcePages) : "—")}", 11, secondary: true).Also(t => t.Margin = new Thickness(26, 4, 0, 0)));
            g.Children.Add(fields);
            card.Child = g;
            sp.Children.Add(card);
            _outlineEditors.Add((s, title, points, layout, visual));
        }
        var add = new Button { Content = "Add slide", HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => { ReadOutlineEdits(); _outline.Slides.Add(new OutlineSlide { Title = "New slide" }); Go(5); };
        sp.Children.Add(add);
        return sp;
    }

    private void ReadOutlineEdits()
    {
        foreach (var (s, t, p, l, v) in _outlineEditors)
        {
            s.Title = t.Text.Trim();
            s.KeyPoints = p.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (l.SelectedItem is ComboBoxItem ci) s.Layout = (string)ci.Tag;
            s.Visual = v.Text;
        }
        if (_outline != null) for (int i = 0; i < _outline.Slides.Count; i++) _outline.Slides[i].Number = i + 1;
    }

    // ------------------------------------------------------------------ slides

    private async Task GenerateSlidesAsync(CancellationToken ct)
    {
        var o = Options();
        _content = await _gen.ContentAsync(_outline!, _index, o, new Progress<string>(Status), ct);
        if (_images is ImageMode.SourceImages or ImageMode.Both or ImageMode.Recommend)
        {
            Status("Placing images from the PDF…");
            await Task.Run(() => PresentationGenerator.AssignSourceImages(_tab.Document, _content), ct);
        }
        if (_images is ImageMode.AiImages or ImageMode.Both or ImageMode.Recommend && _gen.ImageModel != null)
        {
            var want = PresentationGenerator.SlidesWantingImages(_content, _images == ImageMode.Recommend ? Math.Min(2, _maxAiImages) : _maxAiImages);
            if (want.Count > 0 && _gen.ImageModel != null)
            {
                var price = ModelCatalog.Policy.Prices.TryGetValue("image-" + AppServices.Settings.ImageQuality, out var p) ? p[0] : 0.05;
                bool ok = await Dispatcher.InvokeAsync(() => Ui.Confirm("Generate images?", $"Generate {want.Count} image(s) with {_gen.ImageModel}? Roughly ${price * want.Count:0.00} (estimate). Prompts are short generic descriptions written for each slide.", "Generate"));
                if (ok)
                    for (int k = 0; k < want.Count; k++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Status($"Generating image {k + 1} of {want.Count}…");
                        try { await _gen.GenerateImageAsync(_content[want[k]], _imageStyle, AppServices.Settings.ImageQuality, _wide, ct); }
                        catch (AiException ex) when (ex.Kind != AiErrorKind.Cancelled) { Status("An image couldn't be generated: " + ex.Friendly); }
                    }
            }
        }
        _content = PresentationGenerator.SplitOverflowing(_content, _design, o);
        Go(6);
    }

    private FrameworkElement SlidesStep()
    {
        SetHead("Your slides", "Click a slide to edit its text, change its layout, replace its image or regenerate it. Change the design at any time — slides re-flow instantly.");
        var sp = new StackPanel();
        if (_content == null) { sp.Children.Add(Ui.Text("Generate the slides first.", 13, secondary: true)); return sp; }
        var themeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        themeRow.Children.Add(new TextBlock { Text = "Design: ", VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextPrimary") });
        var theme = new ComboBox { Width = 240 };
        foreach (var t in TemplateLibrary.All) theme.Items.Add(new ComboBoxItem { Content = t.Name, Tag = t });
        if (TemplateLibrary.All.All(t => t.Id != _design.Id)) theme.Items.Insert(0, new ComboBoxItem { Content = _design.Name, Tag = _design });
        theme.SelectedIndex = Math.Max(0, theme.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => ((DesignSpec)i.Tag).Id == _design.Id));
        theme.SelectionChanged += (_, _) => { _design = (DesignSpec)((ComboBoxItem)theme.SelectedItem).Tag; _template = null; Go(6); };
        themeRow.Children.Add(theme);
        sp.Children.Add(themeRow);
        var scenes = Compose();
        var wp = new WrapPanel();
        for (int i = 0; i < scenes.Count; i++)
        {
            int idx = i;
            var tile = new StackPanel { Margin = new Thickness(0, 0, 14, 14), Width = 300 };
            var img = new Image { Width = 300, Source = WpfBitmaps.FromEncoded(SlideRenderer.RenderPng(scenes[i], 600)) };
            var btn = new Button { Content = img, Padding = new Thickness(0), BorderBrush = R("Separator"), Cursor = System.Windows.Input.Cursors.Hand };
            btn.Click += (_, _) => EditSlide(idx);
            tile.Children.Add(btn);
            var bar = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            void Tool(string glyph, string tip, Action a) { var b = new Button { Content = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), ToolTip = tip, Padding = new Thickness(6, 2, 6, 2), MinHeight = 0, Margin = new Thickness(3, 0, 0, 0), FontSize = 11 }; b.Click += (_, _) => a(); tools.Children.Add(b); }
            if (idx < _content.Count)
            {
                Tool("", "Move left", () => { if (idx > 0) { (_content[idx - 1], _content[idx]) = (_content[idx], _content[idx - 1]); Go(6); } });
                Tool("", "Move right", () => { if (idx < _content.Count - 1) { (_content[idx + 1], _content[idx]) = (_content[idx], _content[idx + 1]); Go(6); } });
                Tool("", "Regenerate", () => _ = RegenerateAsync(idx, null));
                Tool("", "Remove", () => { _content.RemoveAt(idx); Go(6); });
            }
            DockPanel.SetDock(tools, Dock.Right);
            bar.Children.Add(tools);
            bar.Children.Add(new TextBlock { Text = $"{idx + 1}. {scenes[i].Title}", TextTrimming = TextTrimming.CharacterEllipsis, Foreground = R("TextPrimary"), VerticalAlignment = VerticalAlignment.Center });
            tile.Children.Add(bar);
            wp.Children.Add(tile);
        }
        sp.Children.Add(wp);
        return sp;
    }

    private List<SlideScene> Compose() => PresentationGenerator.Compose(_content!, _design, Options());

    private async Task RegenerateAsync(int idx, string? instruction)
    {
        try
        {
            await BusyAsync($"Regenerating slide {idx + 1}…", async ct => { _content![idx] = await _gen.RegenerateSlideAsync(_content[idx], _index, Options(), instruction, ct); });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Ui.Error("Regenerate slide", ex); }
        Go(6);
    }

    private void EditSlide(int idx)
    {
        if (_content == null || idx >= _content.Count) return;
        var s = _content[idx];
        var w = Ui.MakeWindow($"Slide {idx + 1}", 1000, this, resizable: true);
        w.SizeToContent = SizeToContent.Manual; w.Width = Math.Min(1000, SystemParameters.WorkArea.Width - 40); w.Height = Math.Min(760, SystemParameters.WorkArea.Height - 40);
        var root = new Grid { Margin = new Thickness(18) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var preview = new Image { Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(preview);
        var form = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        var formScroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(formScroll, 1);
        root.Children.Add(formScroll);
        void Redraw()
        {
            var comp = new SlideComposer(_design, Options().Width, Options().Height);
            preview.Source = WpfBitmaps.FromEncoded(SlideRenderer.RenderPng(comp.Compose(s, idx + 1, _content.Count), 1200));
        }
        TextBox Field(string label, string value, bool multi, Action<string> set)
        {
            form.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4), Foreground = R("TextPrimary") });
            var tb = new TextBox { Text = value, AcceptsReturn = multi, TextWrapping = TextWrapping.Wrap, MinHeight = multi ? 90 : 0 };
            tb.TextChanged += (_, _) => { set(tb.Text); Redraw(); };
            form.Children.Add(tb);
            return tb;
        }
        var layout = new ComboBox();
        foreach (var l in SlideLayouts.All) layout.Items.Add(new ComboBoxItem { Content = SlideLayouts.Describe(l), Tag = l });
        layout.SelectedIndex = Array.IndexOf(SlideLayouts.All, s.Layout);
        layout.SelectionChanged += (_, _) => { s.Layout = (string)((ComboBoxItem)layout.SelectedItem).Tag; Redraw(); };
        form.Children.Add(new TextBlock { Text = "Layout", FontWeight = FontWeights.SemiBold, Foreground = R("TextPrimary") });
        form.Children.Add(layout);
        Field("Title", s.Title, false, v => s.Title = v);
        Field("Subtitle", s.Subtitle ?? "", false, v => s.Subtitle = v.Length == 0 ? null : v);
        Field("Bullets (one per line)", string.Join("\n", s.Bullets), true, v => s.Bullets = v.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList());
        if (s.Columns.Count > 0) Field("Columns (Heading: point; point — one column per line)", string.Join("\n", s.Columns.Select(c => c.Heading + ": " + string.Join("; ", c.Points))), true,
            v => s.Columns = v.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => { var parts = l.Split(':', 2); return new ColumnContent { Heading = parts[0].Trim(), Points = parts.Length > 1 ? parts[1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : new() }; }).ToList());
        if (s.Steps.Count > 0) Field("Steps (Label | Title | Text — one per line)", string.Join("\n", s.Steps.Select(x => $"{x.Label} | {x.Title} | {x.Text}")), true,
            v => s.Steps = v.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => { var p = l.Split('|'); return new StepItem { Label = p[0].Trim(), Title = p.Length > 1 ? p[1].Trim() : "", Text = p.Length > 2 ? p[2].Trim() : "" }; }).ToList());
        if (s.Stats.Count > 0) Field("Numbers (Value | Label — one per line)", string.Join("\n", s.Stats.Select(x => $"{x.Value} | {x.Label}")), true,
            v => s.Stats = v.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => { var p = l.Split('|'); return new StatItem { Value = p[0].Trim(), Label = p.Length > 1 ? p[1].Trim() : "" }; }).ToList());
        Field("Speaker notes", s.Notes, true, v => s.Notes = v);
        var imgRow = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var replace = new Button { Content = "Replace image…", Margin = new Thickness(0, 0, 8, 8) };
        replace.Click += async (_, _) =>
        {
            var f = await AppServices.Dialogs.OpenAsync(w, "Image", false, FileFilter.Images);
            if (f.Length == 0) return;
            s.Image = await File.ReadAllBytesAsync(f[0]);
            using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKMemoryStream(s.Image));
            s.ImagePixelWidth = codec?.Info.Width ?? 1000; s.ImagePixelHeight = codec?.Info.Height ?? 750; s.ImageSource = "user";
            Redraw();
        };
        var removeImg = new Button { Content = "Remove image", Margin = new Thickness(0, 0, 8, 8) };
        removeImg.Click += (_, _) => { s.Image = null; Redraw(); };
        var genImg = new Button { Content = "Generate image (AI)…", Margin = new Thickness(0, 0, 8, 8), IsEnabled = _gen.ImageModel != null };
        genImg.Click += async (_, _) =>
        {
            var idea = Ui.Prompt("Generate image", "Describe the image (no private details)", s.ImageIdea ?? s.Title);
            if (string.IsNullOrWhiteSpace(idea)) return;
            s.ImageIdea = idea;
            genImg.IsEnabled = false; genImg.Content = "Generating…";
            try { await _gen.GenerateImageAsync(s, _imageStyle, AppServices.Settings.ImageQuality, _wide); Redraw(); }
            catch (Exception ex) { Ui.Error("Image", ex); }
            finally { genImg.IsEnabled = true; genImg.Content = "Generate image (AI)…"; }
        };
        imgRow.Children.Add(replace); imgRow.Children.Add(removeImg); imgRow.Children.Add(genImg);
        form.Children.Add(imgRow);
        var regen = new Button { Content = "Regenerate with instructions…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        regen.Click += async (_, _) => { var ins = Ui.Prompt("Regenerate slide", "What should change?", "Make it more engaging"); if (ins == null) return; w.Close(); await RegenerateAsync(idx, ins); };
        form.Children.Add(regen);
        var done = Ui.Btn("Done", true, true); done.HorizontalAlignment = HorizontalAlignment.Right; done.Margin = new Thickness(0, 16, 0, 0);
        done.Click += (_, _) => w.Close();
        form.Children.Add(done);
        w.Content = root;
        Redraw();
        w.ShowDialog();
        Go(6);
    }

    // ------------------------------------------------------------------ export

    private FrameworkElement ExportStep()
    {
        SetHead("Check and export", "PDF Studio checks every slide before export: text fit (measured with the real fonts), clipped titles, readable sizes, colour contrast, image proportions and file validity.");
        var sp = new StackPanel();
        if (_content == null) return sp;
        var scenes = Compose();
        var issues = DeckValidator.Validate(scenes, _notes != NotesMode.None);
        if (issues.Count == 0) sp.Children.Add(Ui.Text("✓ No problems found.", 14, true));
        foreach (var g in issues.GroupBy(i => i.Severity).OrderByDescending(g => g.Key))
            foreach (var i in g)
            {
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                var mark = new TextBlock { Text = i.Severity switch { IssueSeverity.Error => "✕", IssueSeverity.Warning => "!", _ => "i" }, Width = 22, FontWeight = FontWeights.Bold, Foreground = i.Severity == IssueSeverity.Error ? R("Danger") : i.Severity == IssueSeverity.Warning ? R("Warning") : R("TextSecondary") };
                row.Children.Add(mark);
                var text = new TextBlock { Text = (i.Slide > 0 ? $"Slide {i.Slide}: " : "") + i.Message, TextWrapping = TextWrapping.Wrap, Foreground = R("TextPrimary") };
                row.Children.Add(text);
                if (i.Slide > 0) { row.Cursor = System.Windows.Input.Cursors.Hand; int s = i.Slide - 1; row.MouseLeftButtonUp += (_, _) => EditSlide(s); }
                sp.Children.Add(row);
            }
        sp.Children.Add(Ui.Text($"\n{scenes.Count} slides · {(_template != null ? "your template " + _template.Name : _design.Name)} · {(_wide ? "16:9" : "4:3")} · notes: {_notes}", 12.5, secondary: true));
        return sp;
    }

    private async Task ExportAsync()
    {
        if (_content == null) return;
        var o = Options();
        var scenes = Compose();
        var issues = DeckValidator.Validate(scenes, _notes != NotesMode.None);
        if (issues.Any(i => i.Severity == IssueSeverity.Error) && !Ui.Confirm("Export anyway?", "Some slides have errors (for example text that doesn't fit). You can fix them by clicking the issue.", "Export anyway")) return;
        var path = await AppServices.Dialogs.SaveAsync(this, "Export to PowerPoint", (_outline?.Title is { Length: > 0 } t ? t : _tab.Document.DisplayName) + ".pptx", null, FileFilter.PowerPoint);
        if (path == null) return;
        try
        {
            if (_template != null) TemplateDeckWriter.Write(_template, _content, path, o);
            else PptxWriter.Write(scenes, path, _design.ToTheme(), _outline?.Title ?? "");
            var errors = DeckValidator.ValidatePackage(path);
            if (errors.Count > 0) Ui.Message("File check", "The presentation was saved, but the Open XML validator reported:\n" + string.Join("\n", errors.Take(5)));
            await AppServices.Finder.NotifyExportedAsync(new[] { path });
            if (Ui.Message("Presentation exported", System.IO.Path.GetFileName(path), "Open", "Show in folder", "Close") is var r && r == 0) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else if (r == 1) await AppServices.Finder.RevealAsync(path);
            Close();
        }
        catch (Exception ex) { Ui.Error("Export", ex); }
    }
}

internal static class FluentExtensions
{
    public static T Also<T>(this T x, Action<T> a) { a(x); return x; }
}
