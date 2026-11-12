using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PdfStudio.Dialogs;

/// <summary>
/// Small modal dialogs built in code with the app's styles: message/confirm, text prompt, password, and a
/// declarative "form" dialog used by the many tool option screens. Every form scrolls, sizes to the screen and
/// keeps its buttons visible.
/// </summary>
public static class Ui
{
    public static Window? Owner => Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;

    public static Window MakeWindow(string title, double width, Window? owner = null, bool resizable = false)
    {
        var w = new Window
        {
            Title = title, Width = width, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = resizable ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize, ShowInTaskbar = false,
            Owner = owner ?? Owner, Background = (Brush)Application.Current.FindResource("PanelBg"), FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            UseLayoutRounding = true,
        };
        w.SourceInitialized += (_, _) => Services.WindowChrome.ApplyDarkTitleBar(w, Services.ThemeService.IsDark);
        // Never taller than the work area; content scrolls instead.
        w.MaxHeight = SystemParameters.WorkArea.Height * 0.92;
        w.MaxWidth = SystemParameters.WorkArea.Width * 0.95;
        return w;
    }

    public static TextBlock Text(string text, double size = 13, bool bold = false, bool secondary = false) => new()
    {
        Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.FindResource(secondary ? "TextSecondary" : "TextPrimary"),
    };

    public static Button Btn(string text, bool accent = false, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button { Content = text, MinWidth = 88, Margin = new Thickness(8, 0, 0, 0), IsDefault = isDefault, IsCancel = isCancel };
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        return b;
    }

    /// <summary>Message with buttons; returns the index of the button pressed (or -1 if closed).</summary>
    public static int Message(string title, string message, params string[] buttons)
    {
        if (buttons.Length == 0) buttons = new[] { "OK" };
        var w = MakeWindow(title, 460);
        int result = -1;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        panel.Children.Add(Text(title, 16, true));
        panel.Children.Add(new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 18), Content = Text(message) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < buttons.Length; i++)
        {
            int k = i;
            var b = Btn(buttons[i], accent: i == 0, isDefault: i == 0, isCancel: i == buttons.Length - 1 && buttons.Length > 1);
            b.Click += (_, _) => { result = k; w.Close(); };
            row.Children.Add(b);
        }
        panel.Children.Add(row);
        w.Content = panel;
        w.ShowDialog();
        return result;
    }

    public static void Info(string title, string message) => Message(title, message, "OK");
    public static bool Confirm(string title, string message, string yes = "Continue", string no = "Cancel") => Message(title, message, yes, no) == 0;
    public static void Error(string title, Exception ex) => Message(title, ex is Core.AI.AiException ai ? ai.Friendly : ex.Message, "OK");

    public static string? Prompt(string title, string label, string initial = "", bool multiline = false)
    {
        var w = MakeWindow(title, 460);
        string? result = null;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        panel.Children.Add(Text(title, 16, true));
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 12, 0, 6), Foreground = (Brush)Application.Current.FindResource("TextSecondary"), TextWrapping = TextWrapping.Wrap });
        var tb = new TextBox { Text = initial, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 90 : 0, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(tb);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var ok = Btn("OK", true, isDefault: !multiline); ok.Click += (_, _) => { result = tb.Text; w.Close(); };
        var cancel = Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        row.Children.Add(cancel); row.Children.Add(ok);
        panel.Children.Add(row);
        w.Content = panel;
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        w.ShowDialog();
        return result;
    }

    public static string? Password(string title, string message)
    {
        var w = MakeWindow(title, 420);
        string? result = null;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        panel.Children.Add(Text(title, 16, true));
        panel.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 10, 0, 10), TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.FindResource("TextSecondary") });
        var pb = new PasswordBox();
        panel.Children.Add(pb);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var ok = Btn("Open", true, true); ok.Click += (_, _) => { result = pb.Password; w.Close(); };
        var cancel = Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        row.Children.Add(cancel); row.Children.Add(ok);
        panel.Children.Add(row);
        w.Content = panel;
        w.Loaded += (_, _) => pb.Focus();
        w.ShowDialog();
        return result;
    }
}

/// <summary>Declarative options form: add fields, show modally, read values. Scrolls when tall; buttons stay visible.</summary>
public sealed class FormDialog
{
    private readonly Window _w;
    private readonly StackPanel _fields = new();
    private readonly Dictionary<string, FrameworkElement> _controls = new();
    private readonly TextBlock _note;
    private bool _ok;
    private readonly Button _okButton;
    private readonly StackPanel _extraButtons = new() { Orientation = Orientation.Horizontal };
    public Func<FormDialog, string?>? Validate { get; set; }

    public FormDialog(string title, string? subtitle = null, string okText = "OK", double width = 520)
    {
        _w = Ui.MakeWindow(title, width, resizable: true);
        var root = new DockPanel { Margin = new Thickness(0) };
        var header = new StackPanel { Margin = new Thickness(24, 20, 24, 4) };
        header.Children.Add(Ui.Text(title, 17, true));
        if (subtitle != null) { var s = Ui.Text(subtitle, 12.5, secondary: true); s.Margin = new Thickness(0, 4, 0, 0); header.Children.Add(s); }
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var footer = new DockPanel { Margin = new Thickness(24, 10, 24, 18), LastChildFill = false };
        _note = Ui.Text("", 12, secondary: true); _note.MaxWidth = width - 260;
        footer.Children.Add(_extraButtons);
        footer.Children.Add(_note);
        _okButton = Ui.Btn(okText, true, true);
        _okButton.Click += (_, _) =>
        {
            var err = Validate?.Invoke(this);
            if (err != null) { _note.Text = err; _note.Foreground = (Brush)Application.Current.FindResource("Danger"); return; }
            _ok = true; _w.Close();
        };
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => _w.Close();
        DockPanel.SetDock(_okButton, Dock.Right); DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(_okButton); footer.Children.Add(cancel);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new Border { Padding = new Thickness(24, 8, 24, 8), Child = _fields } });
        _w.Content = root;
    }

    public Window Window => _w;
    public void SetNote(string text) => _note.Text = text;
    public void AddButton(string text, Action<FormDialog> onClick) { var b = Ui.Btn(text); b.Margin = new Thickness(0, 0, 8, 0); b.Click += (_, _) => onClick(this); _extraButtons.Children.Add(b); }

    private void Row(string label, FrameworkElement control, string? help = null)
    {
        var p = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
        if (!string.IsNullOrEmpty(label)) p.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 5), Foreground = (Brush)Application.Current.FindResource("TextPrimary") });
        p.Children.Add(control);
        if (help != null) { var h = Ui.Text(help, 11.5, secondary: true); h.Margin = new Thickness(0, 4, 0, 0); p.Children.Add(h); }
        _fields.Children.Add(p);
    }

    public FormDialog Section(string title) { _fields.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Style = (Style)Application.Current.FindResource("PanelSectionHeader") }); return this; }
    public FormDialog Note(string text) { var t = Ui.Text(text, 12.5, secondary: true); t.Margin = new Thickness(0, 6, 0, 6); _fields.Children.Add(t); return this; }
    public FormDialog Element(FrameworkElement e) { _fields.Children.Add(e); return this; }

    public FormDialog TextField(string key, string label, string value = "", string? help = null, bool multiline = false)
    {
        var tb = new TextBox { Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 80 : 0 };
        _controls[key] = tb; Row(label, tb, help); return this;
    }

    public FormDialog PasswordField(string key, string label, string? help = null) { var pb = new PasswordBox(); _controls[key] = pb; Row(label, pb, help); return this; }

    public FormDialog Number(string key, string label, double value, double min, double max, string? help = null)
    {
        var tb = new TextBox { Text = value.ToString(System.Globalization.CultureInfo.CurrentCulture), Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Tag = (min, max) };
        _controls[key] = tb; Row(label, tb, help); return this;
    }

    public FormDialog Choice(string key, string label, IEnumerable<string> options, string? selected = null, string? help = null, Action<string>? changed = null)
    {
        var cb = new ComboBox { ItemsSource = options.ToList(), MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        cb.SelectedItem = selected ?? options.FirstOrDefault();
        if (changed != null) cb.SelectionChanged += (_, _) => changed(cb.SelectedItem as string ?? "");
        _controls[key] = cb; Row(label, cb, help); return this;
    }

    public FormDialog Radio(string key, string label, IEnumerable<(string value, string text, string? detail)> options, string selected)
    {
        var p = new StackPanel();
        string group = Guid.NewGuid().ToString("N");
        foreach (var (value, text, detail) in options)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.FindResource("TextPrimary") });
            if (detail != null) content.Children.Add(Ui.Text(detail, 11.5, secondary: true));
            var rb = new RadioButton { GroupName = group, Content = content, Tag = value, IsChecked = value == selected, Margin = new Thickness(0, 4, 0, 4) };
            p.Children.Add(rb);
        }
        _controls[key] = p; Row(label, p); return this;
    }

    public FormDialog Check(string key, string text, bool value, string? help = null)
    {
        var cb = new CheckBox { Content = text, IsChecked = value };
        _controls[key] = cb; Row("", cb, help); return this;
    }

    public FormDialog FilePicker(string key, string label, string value, Func<Task<string?>> pick, string? help = null)
    {
        var tb = new TextBox { Text = value };
        var b = new Button { Content = "Choose…", Margin = new Thickness(8, 0, 0, 0) };
        b.Click += async (_, _) => { var p = await pick(); if (p != null) tb.Text = p; };
        var dp = new DockPanel();
        DockPanel.SetDock(b, Dock.Right);
        dp.Children.Add(b); dp.Children.Add(tb);
        _controls[key] = tb; Row(label, dp, help); return this;
    }

    public string Str(string key) => _controls[key] switch
    {
        TextBox t => t.Text, PasswordBox p => p.Password, ComboBox c => c.SelectedItem as string ?? c.Text,
        StackPanel s => s.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? "",
        _ => "",
    };
    public bool Bool(string key) => (_controls[key] as CheckBox)?.IsChecked == true;
    public double Num(string key, double fallback = 0)
    {
        if (_controls[key] is not TextBox t || !double.TryParse(t.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var v)) return fallback;
        if (t.Tag is ValueTuple<double, double> range) v = Math.Clamp(v, range.Item1, range.Item2);
        return v;
    }
    public T Control<T>(string key) where T : FrameworkElement => (T)_controls[key];

    public bool Show() { _w.ShowDialog(); return _ok; }
}
