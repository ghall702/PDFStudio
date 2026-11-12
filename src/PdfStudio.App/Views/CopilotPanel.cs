using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using PdfStudio.Core.AI;
using PdfStudio.Core.Conversion;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;

namespace PdfStudio.Views;

public partial class DocumentView
{
    public void OpenCopilot(string? action)
    {
        Tab.CopilotOpen = true;
        UpdateRightPanel();
        if (action != null && RightContent.Content is CopilotPanel cp) cp.RunPreset(action);
    }

    internal int CurrentPageIndex => View.CurrentPage;
    internal void OpenCopilotClosed() => UpdateRightPanel();
    internal IReadOnlyList<int> SelectedPageIndices => SelectedPages;
}

/// <summary>Ask Copilot sidebar. Everything stays local until a request is sent (with a confirmation of what and roughly what it costs).</summary>
public sealed partial class CopilotPanel : DockPanel
{
    private readonly DocumentView _view;
    private DocumentTab Tab => _view.Tab;
    private readonly ComboBox _scope = new();
    private readonly StackPanel _messages = new() { Margin = new Thickness(12, 6, 12, 6) };
    private readonly ScrollViewer _scroll;
    private readonly TextBox _input;
    private readonly Button _send, _stop;
    private readonly TextBlock _status;
    private CancellationTokenSource? _cts;
    private string? _selection;

    private static Brush R(string k) => (Brush)Application.Current.FindResource(k);

    public CopilotPanel(DocumentView view)
    {
        _view = view;
        LastChildFill = true;
        // Header
        var head = new DockPanel { Margin = new Thickness(14, 12, 10, 6) };
        var close = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 10, Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        close.Click += (_, _) => { Tab.CopilotOpen = false; view.OpenCopilotClosed(); };
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(160, 110, 255)), BorderThickness = new Thickness(1.6), CornerRadius = new CornerRadius(9), Padding = new Thickness(5, 0, 5, 1), Child = new TextBlock { Text = "ai", FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(140, 90, 240)) } });
        title.Children.Add(new TextBlock { Text = "Ask Copilot", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0), Foreground = R("TextPrimary") });
        head.Children.Add(title);
        SetDock(head, Dock.Top);
        Children.Add(head);

        var scopeRow = new DockPanel { Margin = new Thickness(14, 0, 14, 6) };
        scopeRow.Children.Add(new TextBlock { Text = "Use: ", VerticalAlignment = VerticalAlignment.Center, Foreground = R("TextSecondary"), FontSize = 12 });
        foreach (var s in new[] { "Relevant sections", "Current page", "Selected pages", "Selected text", "Entire document" }) _scope.Items.Add(s);
        _scope.SelectedIndex = 0;
        scopeRow.Children.Add(_scope);
        SetDock(scopeRow, Dock.Top);
        Children.Add(scopeRow);

        // Quick actions
        var chips = new WrapPanel { Margin = new Thickness(12, 0, 12, 6) };
        void Chip(string text, Action a) { var b = new Button { Content = text, FontSize = 12, Padding = new Thickness(10, 3, 10, 3), MinHeight = 0, Margin = new Thickness(0, 0, 6, 6) }; b.Click += (_, _) => a(); chips.Children.Add(b); }
        Chip("Summarise ▾", ShowSummaryMenu);
        Chip("Key points", () => RunPreset("key-points"));
        Chip("Explain selection", () => RunAction(CopilotAction.Explain, "Explain", requireSelection: true));
        Chip("Simplify", () => RunAction(CopilotAction.Simplify, "Simplify", requireSelection: true));
        Chip("More ▾", ShowMoreMenu);
        SetDock(chips, Dock.Top);
        Children.Add(chips);

        // Input
        var bottom = new DockPanel { Margin = new Thickness(12, 6, 12, 12) };
        _status = new TextBlock { FontSize = 11, Foreground = R("TextSecondary"), Margin = new Thickness(2, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
        SetDock(_status, Dock.Top);
        bottom.Children.Add(_status);
        _send = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Style = (Style)Application.Current.FindResource("AccentButton"), Width = 38, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Send (Enter)" };
        _stop = new Button { Content = "", FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), Width = 38, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Stop", Visibility = Visibility.Collapsed };
        _send.Click += (_, _) => _ = AskAsync(_input!.Text);
        _stop.Click += (_, _) => _cts?.Cancel();
        SetDock(_send, Dock.Right); SetDock(_stop, Dock.Right);
        bottom.Children.Add(_send); bottom.Children.Add(_stop);
        _input = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 140, MinHeight = 38, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _input.KeyDown += (_, e) => { if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { e.Handled = true; _ = AskAsync(_input.Text); } };
        bottom.Children.Add(_input);
        SetDock(bottom, Dock.Bottom);
        Children.Add(bottom);

        _scroll = new ScrollViewer { Content = _messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Children.Add(_scroll);

        foreach (var m in Tab.Chat) AddBubble(m);
        if (Tab.Chat.Count == 0) Intro();
        UpdateStatus();
    }

    private void Intro()
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = R("TextSecondary"), FontSize = 12.5, Margin = new Thickness(2, 6, 2, 10) };
        t.Text = AppServices.Settings.AiEnabled && AppServices.HasApiKey
            ? "Ask anything about this document — “What actions are required?”, “What does page 15 say?”. Answers cite pages; click a citation to jump there.\n\nThe document is indexed on this PC. Only the parts needed are sent, after you confirm."
            : "Ask Copilot needs your OpenAI API key (Settings ▸ AI & OpenAI). Everything else works offline.";
        _messages.Children.Add(t);
    }

    private void UpdateStatus()
    {
        var model = AppServices.Settings.DefaultModel ?? "no model selected";
        var mo = AppServices.Ledger.ThisMonth;
        _status.Text = $"{model} · this month ≈ ${mo.usd:0.00} (estimate)";
    }

    public void SelectionChanged(string? text) { _selection = text; if (!string.IsNullOrEmpty(text)) _scope.SelectedIndex = 3; }

    private CopilotScope Scope => _scope.SelectedIndex switch { 1 => CopilotScope.CurrentPage, 2 => CopilotScope.SelectedPages, 3 => CopilotScope.SelectedText, 4 => CopilotScope.EntireDocument, _ => CopilotScope.RelevantSections };

    private void ShowSummaryMenu()
    {
        var m = new ContextMenu();
        foreach (var (k, text) in new[] { (SummaryKind.Brief, "Brief summary"), (SummaryKind.Detailed, "Detailed summary"), (SummaryKind.Executive, "Executive summary"), (SummaryKind.KeyPoints, "Key points"), (SummaryKind.PageByPage, "Page by page"), (SummaryKind.SectionBySection, "Section by section"), (SummaryKind.Custom, "Custom…") })
        {
            var mi = new MenuItem { Header = text };
            var kind = k;
            mi.Click += (_, _) =>
            {
                string? custom = kind == SummaryKind.Custom ? Ui.Prompt("Custom summary", "What should the summary focus on?") : null;
                if (kind == SummaryKind.Custom && string.IsNullOrWhiteSpace(custom)) return;
                _ = RunAsync(CopilotService.SummaryPrompt(kind, custom), text, ScopeForWholeDoc(), "Summary");
            };
            m.Items.Add(mi);
        }
        m.IsOpen = true;
    }

    private CopilotScope ScopeForWholeDoc() => Scope is CopilotScope.RelevantSections ? CopilotScope.EntireDocument : Scope;

    private void ShowMoreMenu()
    {
        var m = new ContextMenu();
        void Item(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        Item("Rewrite selection", () => RunAction(CopilotAction.Rewrite, "Rewrite", true));
        Item("Translate selection…", () => { var to = Ui.Prompt("Translate", "Into which language?", AppServices.Settings.TranslationTargetLanguage); if (!string.IsNullOrWhiteSpace(to)) _ = RunAsync($"Translate the content into {to}. Output only the translation.", $"Translate into {to}", CopilotScope.SelectedText, "Translate"); });
        Item("Extract key information", () => RunPreset("key-info"));
        Item("Glossary", () => RunAction(CopilotAction.Glossary, "Glossary"));
        Item("Questions & answers", () => RunAction(CopilotAction.Questions, "Questions"));
        Item("Revision notes", () => RunAction(CopilotAction.RevisionNotes, "Revision notes"));
        Item("Study notes", () => RunPreset("study-notes"));
        Item("Extract tables", () => RunAction(CopilotAction.ExtractTables, "Tables"));
        Item("Action points", () => RunAction(CopilotAction.ActionPoints, "Action points"));
        Item("Word report", () => RunPreset("word-report"));
        m.Items.Add(new Separator());
        Item("Generate presentation…", () => _ = MainWindow.Instance!.Tools.RunAsync("presentation"));
        Item("Translate whole document…", () => _ = MainWindow.Instance!.Tools.RunAsync("translate"));
        Item("Clear conversation", () => { Tab.Chat.Clear(); _messages.Children.Clear(); Intro(); });
        m.IsOpen = true;
    }

    public void RunPreset(string id)
    {
        switch (id)
        {
            case "summary": ShowSummaryMenu(); break;
            case "key-points": _ = RunAsync(CopilotService.SummaryPrompt(SummaryKind.KeyPoints, null), "Key points", ScopeForWholeDoc(), "Summary"); break;
            case "key-info": RunAction(CopilotAction.ExtractKeyInformation, "Key information"); break;
            case "study-notes": RunAction(CopilotAction.StudyNotes, "Study notes"); break;
            case "word-report": RunAction(CopilotAction.WordReport, "Word report", exportWord: true); break;
        }
    }

    private void RunAction(CopilotAction a, string label, bool requireSelection = false, bool exportWord = false)
    {
        var scope = requireSelection ? CopilotScope.SelectedText : ScopeForWholeDoc();
        if (scope == CopilotScope.SelectedText && string.IsNullOrWhiteSpace(_selection)) { Ui.Info(label, "Select some text in the document first (Read mode), or choose another “Use” option."); return; }
        _ = RunAsync(CopilotService.ActionPrompt(a), label, scope, label, exportWord);
    }

    // ------------------------------------------------------------------ requests

    private async Task<(CopilotService svc, DocumentIndex index)?> PrepareAsync()
    {
        if (!ToolRunner.EnsureAi(Window.GetWindow(this))) return null;
        if (AppServices.Models.Count == 0) { try { await AppServices.RefreshModelsAsync(); } catch (AiException ex) { Ui.Info("Ask Copilot", ex.Friendly); return null; } }
        _status.Text = "Indexing document on this PC…";
        var index = await Tab.GetIndexAsync(new Progress<double>(p => _status.Text = $"Indexing document on this PC… {p:P0}"));
        UpdateStatus();
        return (AppServices.CreateCopilot(), index);
    }

    private async Task AskAsync(string question)
    {
        question = question.Trim();
        if (question.Length == 0 || _cts != null) return;
        var prep = await PrepareAsync();
        if (prep == null) return;
        var (svc, index) = prep.Value;
        var scope = Scope;
        if (scope == CopilotScope.SelectedText && string.IsNullOrWhiteSpace(_selection)) scope = CopilotScope.RelevantSections;
        var plan = svc.PlanQuestion(index, question, scope, _selection, _view.SelectedPageIndices, _view.CurrentPageIndex);
        if (plan.Warning != null && scope != CopilotScope.RelevantSections) _status.Text = plan.Warning;
        if (!ToolRunner.ConfirmUpload($"{plan.Basis.ToLowerInvariant().Replace("based on ", "")} (≈{plan.EstimatedInputTokens:N0} tokens)", plan.EstimatedUsd, 0)) return;
        _input.Text = "";
        var history = Tab.Chat.Where(c => !c.FromUser && !c.Busy && c.Question.Length > 0).Select(c => (c.Question, c.Text)).ToList();
        var user = new ChatMessage { FromUser = true, Text = question };
        Tab.Chat.Add(user); AddBubble(user);
        var answer = new ChatMessage { Question = question, Busy = true, Basis = plan.Basis };
        Tab.Chat.Add(answer);
        var bubble = AddBubble(answer);
        await Stream(answer, bubble, ct => svc.AskAsync(index, question, scope, history, d => Dispatcher.BeginInvoke(() => { answer.Text += d; Render(bubble, answer); }), _selection, _view.SelectedPageIndices, _view.CurrentPageIndex, ct));
    }

    private async Task RunAsync(string instruction, string label, CopilotScope scope, string op, bool exportWord = false)
    {
        if (_cts != null) return;
        var prep = await PrepareAsync();
        if (prep == null) return;
        var (svc, index) = prep.Value;
        var plan = svc.PlanRun(index, scope, _view.SelectedPageIndices, _view.CurrentPageIndex, _selection);
        if (!ToolRunner.ConfirmUpload($"{plan.Basis.ToLowerInvariant().Replace("based on ", "")} (≈{plan.EstimatedInputTokens:N0} tokens{(plan.Requests > 1 ? $", {plan.Requests} requests" : "")})", plan.EstimatedUsd, index.PagesWithoutText.Intersect(plan.Pages).Count())) return;
        var user = new ChatMessage { FromUser = true, Text = label };
        Tab.Chat.Add(user); AddBubble(user);
        var answer = new ChatMessage { Question = label, Busy = true, Basis = plan.Basis };
        Tab.Chat.Add(answer);
        var bubble = AddBubble(answer);
        await Stream(answer, bubble, ct => svc.RunAsync(index, instruction, scope, d => Dispatcher.BeginInvoke(() => { answer.Text += d; Render(bubble, answer); }), _selection, _view.SelectedPageIndices, _view.CurrentPageIndex, op, ct));
        if (exportWord && !answer.Busy && answer.Text.Length > 0) await ExportWordAsync(answer);
    }

    private async Task Stream(ChatMessage answer, Border bubble, Func<CancellationToken, Task<CopilotAnswer>> call)
    {
        _cts = new CancellationTokenSource();
        _send.Visibility = Visibility.Collapsed; _stop.Visibility = Visibility.Visible;
        try
        {
            var r = await Task.Run(() => call(_cts.Token));
            answer.Text = r.Text;
            answer.Basis = r.Basis;
            answer.Pages = r.CitedPages;
            answer.Cost = $"{r.Usage.InputTokens:N0} in / {r.Usage.OutputTokens:N0} out tokens{(r.EstimatedUsd is { } u ? $" · ≈ ${u:0.000}" : "")}";
        }
        catch (Exception ex)
        {
            var msg = ex is AiException ai ? ai.Friendly : ex.InnerException is AiException ai2 ? ai2.Friendly : ex.Message;
            answer.Text = (answer.Text.Length > 0 ? answer.Text + "\n\n" : "") + (ex is AiException { Kind: AiErrorKind.Cancelled } ? "_Stopped._" : "⚠ " + msg);
        }
        finally
        {
            answer.Busy = false;
            _cts = null;
            _send.Visibility = Visibility.Visible; _stop.Visibility = Visibility.Collapsed;
            Render(bubble, answer);
            UpdateStatus();
        }
    }

    // ------------------------------------------------------------------ rendering

    private Border AddBubble(ChatMessage m)
    {
        var b = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(m.FromUser ? 40 : 0, 6, m.FromUser ? 0 : 12, 6), HorizontalAlignment = m.FromUser ? HorizontalAlignment.Right : HorizontalAlignment.Stretch };
        b.Background = m.FromUser ? R("Accent") : R("CardBg");
        Render(b, m);
        _messages.Children.Add(b);
        _scroll.ScrollToEnd();
        return b;
    }

    private void Render(Border b, ChatMessage m)
    {
        if (m.FromUser) { b.Child = new TextBlock { Text = m.Text, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, FontSize = 13 }; return; }
        var sp = new StackPanel();
        if (m.Basis != null) sp.Children.Add(new TextBlock { Text = m.Basis, FontSize = 11, Foreground = R("TextSecondary"), Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap });
        var viewer = new FlowDocumentScrollViewer { Document = MarkdownView.Render(m.Text.Length == 0 && m.Busy ? "…" : m.Text, p => _view.GoTo(p, null)), VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsToolBarVisible = false };
        viewer.PreviewMouseWheel += (s, e) => { e.Handled = true; _scroll.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent }); };
        sp.Children.Add(viewer);
        if (!m.Busy && m.Text.Length > 0)
        {
            var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            void Act(string text, Action a) { var btn = new Button { Content = text, Style = (Style)Application.Current.FindResource("LinkButton"), FontSize = 12, Margin = new Thickness(0, 0, 14, 0) }; btn.Click += (_, _) => a(); actions.Children.Add(btn); }
            Act("Copy", () => Clipboard.SetText(m.Text));
            Act("Export to Word", () => _ = ExportWordAsync(m));
            if (m.Text.Contains("|---") || m.Text.Contains("| ---")) Act("Export tables to Excel", () => _ = ExportExcelAsync(m));
            sp.Children.Add(actions);
            if (m.Cost != null) sp.Children.Add(new TextBlock { Text = m.Cost, FontSize = 10.5, Foreground = R("TextTertiary"), Margin = new Thickness(0, 4, 0, 0) });
        }
        b.Child = sp;
        if (_scroll.VerticalOffset >= _scroll.ScrollableHeight - 60) _scroll.ScrollToEnd();
    }

    private async Task ExportWordAsync(ChatMessage m)
    {
        var path = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Export to Word", $"{_view.Document.DisplayName} - {m.Question}.docx", null, FileFilter.Word);
        if (path == null) return;
        var model = MarkdownToDoc.Convert(m.Text, m.Question);
        DocxWriter.Write(model, path);
        await AppServices.Finder.NotifyExportedAsync(new[] { path });
        MainWindow.Instance?.ShowToast("Exported to Word");
    }

    private async Task ExportExcelAsync(ChatMessage m)
    {
        var tables = MarkdownToDoc.Convert(m.Text).AllBlocks.OfType<TableBlock>().ToList();
        if (tables.Count == 0) return;
        var path = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Export tables", $"{_view.Document.DisplayName} tables.xlsx", null, FileFilter.Excel);
        if (path == null) return;
        PdfConverter.WriteXlsx(path, tables.Select((t, i) => ($"Table {i + 1}", t.Rows)).ToList());
        await AppServices.Finder.NotifyExportedAsync(new[] { path });
    }
}

/// <summary>Minimal Markdown → FlowDocument (headings, lists, tables, bold/italic, code) with clickable [p. N] citations.</summary>
public static partial class MarkdownView
{
    public static FlowDocument Render(string md, Action<int> goToPage)
    {
        var doc = new FlowDocument { FontFamily = new FontFamily("Segoe UI"), FontSize = 13, PagePadding = new Thickness(0), Foreground = (Brush)Application.Current.FindResource("TextPrimary") };
        var model = MarkdownToDoc.Convert(md);
        List? list = null;
        foreach (var block in model.AllBlocks)
        {
            if (block is ParagraphBlock p)
            {
                var para = new Paragraph { Margin = new Thickness(0, p.HeadingLevel > 0 ? 8 : 2, 0, 4) };
                if (p.HeadingLevel > 0) { para.FontWeight = FontWeights.SemiBold; para.FontSize = p.HeadingLevel == 1 ? 16 : p.HeadingLevel == 2 ? 14.5 : 13.5; }
                foreach (var s in p.Spans) AddInlines(para.Inlines, s, goToPage);
                if (p.ListLevel >= 0)
                {
                    if (list == null) { list = new List { MarkerStyle = p.Numbered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc, Margin = new Thickness(0, 2, 0, 4), Padding = new Thickness(18 + p.ListLevel * 14, 0, 0, 0) }; doc.Blocks.Add(list); }
                    list.ListItems.Add(new ListItem(para));
                }
                else { list = null; doc.Blocks.Add(para); }
            }
            else if (block is TableBlock t)
            {
                list = null;
                var table = new Table { CellSpacing = 0, BorderBrush = (Brush)Application.Current.FindResource("Separator"), BorderThickness = new Thickness(0.5) };
                int cols = t.Rows.Max(r => r.Count);
                for (int c = 0; c < cols; c++) table.Columns.Add(new TableColumn());
                var group = new TableRowGroup();
                for (int r = 0; r < t.Rows.Count; r++)
                {
                    var row = new TableRow();
                    for (int c = 0; c < cols; c++)
                    {
                        var para = new Paragraph(new Run(c < t.Rows[r].Count ? t.Rows[r][c] : "")) { Margin = new Thickness(4, 2, 4, 2), FontSize = 12 };
                        if (r == 0) para.FontWeight = FontWeights.SemiBold;
                        row.Cells.Add(new TableCell(para) { BorderBrush = (Brush)Application.Current.FindResource("Separator"), BorderThickness = new Thickness(0.5) });
                    }
                    group.Rows.Add(row);
                }
                table.RowGroups.Add(group);
                doc.Blocks.Add(table);
            }
        }
        return doc;
    }

    private static void AddInlines(InlineCollection inlines, TextSpan s, Action<int> goToPage)
    {
        int last = 0;
        foreach (Match m in CiteRx().Matches(s.Text))
        {
            if (m.Index > last) inlines.Add(Styled(new Run(s.Text[last..m.Index]), s));
            int page = int.Parse(m.Groups[1].Value);
            var link = new Hyperlink(new Run(m.Value)) { Foreground = (Brush)Application.Current.FindResource("Accent"), TextDecorations = null, Cursor = Cursors.Hand, ToolTip = $"Go to page {page}" };
            link.Click += (_, _) => goToPage(page - 1);
            inlines.Add(link);
            last = m.Index + m.Length;
        }
        if (last < s.Text.Length) inlines.Add(Styled(new Run(s.Text[last..]), s));
    }

    private static Inline Styled(Run r, TextSpan s)
    {
        if (s.Bold) r.FontWeight = FontWeights.SemiBold;
        if (s.Italic) r.FontStyle = FontStyles.Italic;
        if (s.Font == "Consolas") { r.FontFamily = new FontFamily("Consolas"); r.Background = (Brush)Application.Current.FindResource("CardHover"); }
        return r;
    }

    [GeneratedRegex(@"\[(?:[AB] )?p(?:p|age)?\.?\s*(\d{1,5})(?:[–-]\d+)?\]")] private static partial Regex CiteRx();
}
