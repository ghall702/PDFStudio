using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PdfStudio.Controls;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Services;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;

namespace PdfStudio.Views;

public partial class DocumentView
{
    // ------------------------------------------------------------------ page operations

    /// <summary>Pages explicitly selected in the grid or sidebar (empty when nothing is selected).</summary>
    public IReadOnlyList<int> ExplicitSelectedPages => (Tab.Mode == DocumentMode.Pages ? Grid : Thumbs).Selection.OrderBy(i => i).ToList();

    private IReadOnlyList<int> SelectedPages
    {
        get
        {
            var g = Tab.Mode == DocumentMode.Pages ? Grid : Thumbs;
            return g.Selection.Count > 0 ? g.Selection.OrderBy(i => i).ToList() : new List<int> { View.CurrentPage };
        }
    }

    private void PageOp(string name, Action<IReadOnlyList<int>> op)
    {
        var sel = SelectedPages;
        Try(name, () => op(sel));
    }

    private void InsertBlank()
    {
        var at = SelectedPages.Max() + 1;
        var size = Document.GetPage(Math.Clamp(at - 1, 0, Document.PageCount - 1));
        Try("Insert page", () => Document.InsertBlankPage(at, size.Width, size.Height));
        Grid.Select(at);
    }

    private async Task AppendFileAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(Window.GetWindow(this), "Append file", true, FileFilter.Pdf, FileFilter.Images, FileFilter.Office);
        if (files.Length > 0) await InsertFilesAsync(files, Document.PageCount);
    }

    /// <summary>Inserts PDFs (and images / Office files, converted first) at a page position — one undo step per file.</summary>
    public async Task InsertFilesAsync(string[] files, int at)
    {
        foreach (var f in files)
        {
            try
            {
                var ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                string pdf = f;
                bool temp = false;
                if (ext != ".pdf")
                {
                    pdf = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-" + Guid.NewGuid().ToString("N") + ".pdf");
                    temp = true;
                    if (ToolRunner.IsImage(ext)) await Task.Run(() => ImagesToPdf.Convert(new[] { f }, pdf, new ImagesToPdfOptions { Paper = PaperSize.FitImage }));
                    else await PdfConverter.OfficeToPdfAsync(f, pdf);
                }
                var src = await _main.OpenWithPasswordAsync(pdf);
                if (src == null) continue;
                using (src)
                {
                    int n = await Task.Run(() => Document.InsertPagesFrom(src, null, at, "Insert " + System.IO.Path.GetFileName(f)));
                    SetStatus($"Inserted {n} page{(n == 1 ? "" : "s")} from {System.IO.Path.GetFileName(f)}");
                    at += n;
                }
                if (temp) try { File.Delete(pdf); } catch { }
            }
            catch (Exception ex) { Ui.Message("Couldn't insert " + System.IO.Path.GetFileName(f), ex.Message); }
        }
    }

    public const string ClipboardPagesFormat = "PDFStudio.PagesPdf";

    private void CopyPages()
    {
        var pages = SelectedPages;
        using var nd = Document.ExtractToNewDocument(pages.ToList());
        var bytes = nd.SaveToBytes(new SaveOptions { BecomeDocumentPath = false });
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Document.DisplayName} - pages {Core.Tools.PageRange.Format(pages)}.pdf");
        File.WriteAllBytes(file, bytes);
        var data = new DataObject();
        data.SetData(ClipboardPagesFormat, new MemoryStream(bytes));
        data.SetFileDropList(new System.Collections.Specialized.StringCollection { file });
        Clipboard.SetDataObject(data, true);
        SetStatus($"Copied {pages.Count} page{(pages.Count == 1 ? "" : "s")}");
    }

    private void PastePages()
    {
        int at = SelectedPages.Max() + 1;
        try
        {
            if (Clipboard.GetData(ClipboardPagesFormat) is MemoryStream ms)
            {
                using var src = PdfDocument.OpenBytes(ms.ToArray());
                Document.InsertPagesFrom(src, null, at, "Paste Pages");
            }
            else if (Clipboard.ContainsFileDropList()) _ = InsertFilesAsync(Clipboard.GetFileDropList().Cast<string>().ToArray(), at);
            else if (Clipboard.ContainsImage())
            {
                var png = WpfBitmaps.ToPng(Clipboard.GetImage()!);
                var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-paste.png");
                File.WriteAllBytes(tmp, png);
                _ = InsertFilesAsync(new[] { tmp }, at);
            }
            else SetStatus("Nothing to paste");
        }
        catch (Exception ex) { Ui.Message("Paste failed", ex.Message); }
    }

    private void DeletePages()
    {
        var sel = SelectedPages;
        if (sel.Count >= Document.PageCount) { Ui.Info("Can't delete every page", "A PDF needs at least one page."); return; }
        Try("Delete pages", () => Document.DeletePages(sel.ToList()));
        Grid.Selection.Clear(); Thumbs.Selection.Clear();
        SetStatus($"Deleted {sel.Count} page{(sel.Count == 1 ? "" : "s")} — Ctrl+Z to undo");
    }

    private async Task ExtractAsync()
    {
        var pages = SelectedPages;
        var path = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Extract pages", $"{Document.DisplayName} - pages {Core.Tools.PageRange.Format(pages)}.pdf", DefaultFolder, FileFilter.Pdf);
        if (path == null) return;
        await Task.Run(() => Document.ExtractPages(pages.ToList(), path));
        await AppServices.Finder.NotifyExportedAsync(new[] { path });
        SetStatus($"Extracted to {System.IO.Path.GetFileName(path)}");
    }

    /// <summary>Temp PDF of dragged pages so Explorer/Finder receive a real file (extract by dragging to a folder).</summary>
    private string? ExportPagesForDrag(int[] pages)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PDFStudio-drag", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var name = Core.Tools.PageImageExporter.Sanitize($"{Document.DisplayName} - {(pages.Length == 1 ? "page " + (pages[0] + 1) : "pages " + Core.Tools.PageRange.Format(pages))}") + ".pdf";
        var path = System.IO.Path.Combine(dir, name);
        Document.ExtractPages(pages, path);
        return path;
    }

    private void ShowGridMenu(PageGrid g, Point p)
    {
        var m = new ContextMenu { PlacementTarget = g, Placement = PlacementMode.RelativePoint, HorizontalOffset = p.X, VerticalOffset = p.Y };
        void Item(string text, Action a, string? key = null) { var mi = new MenuItem { Header = text, InputGestureText = key ?? "" }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        Item("Open page", () => { SetGrid(false); View.ScrollToPage(SelectedPages[0], animate: false); });
        m.Items.Add(new Separator());
        Item("Rotate right", () => PageOp("Rotate", s => Document.RotatePages(s, 1)));
        Item("Rotate left", () => PageOp("Rotate", s => Document.RotatePages(s, -1)));
        Item("Duplicate", () => PageOp("Duplicate", s => Document.DuplicatePages(s)));
        Item("Insert blank page after", InsertBlank);
        m.Items.Add(new Separator());
        Item("Copy", CopyPages, "Ctrl+C");
        Item("Paste after", PastePages, "Ctrl+V");
        Item("Extract…", () => _ = ExtractAsync());
        Item("Export as images…", () => _ = _main.Tools.RunAsync("pdf-to-images"));
        m.Items.Add(new Separator());
        Item("Delete", DeletePages, "Del");
        m.IsOpen = true;
    }

    // ------------------------------------------------------------------ save / print / export

    private string? DefaultFolder => Document.FilePath != null ? System.IO.Path.GetDirectoryName(Document.FilePath) : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    public async Task<bool> SaveAsync()
    {
        CommitTextEdit();
        if (Document.FilePath == null) return await SaveAsAsync();
        if (RedactedSinceSave)
        {
            int choice = Ui.Message("Save redacted document", "Redacted documents are saved as a separate copy by default, so the original stays intact for your records.", "Save redacted copy…", "Replace original", "Cancel");
            if (choice is 2 or < 0) return false;
            if (choice == 0)
            {
                var copy = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Save redacted copy", Document.DisplayName + " (redacted).pdf", DefaultFolder, FileFilter.Pdf);
                if (copy == null) return false;
                if (copy.Equals(Document.FilePath, StringComparison.OrdinalIgnoreCase) && !Ui.Confirm("Replace original?", "That's the original file. Replace it with the redacted version?", "Replace")) return false;
                if (!await SaveToAsync(copy)) return false;
                RedactedSinceSave = false;
                return true;
            }
            RedactedSinceSave = false;
        }
        if (Document.SignatureCount > 0 && Document.Undo.CanUndo && AppServices.Settings.WarnBeforeInvalidatingSignatures
            && !Ui.Confirm("Digital signatures", "This document is digitally signed. Saving your changes will invalidate the existing signatures.", "Save anyway")) return false;
        return await SaveToAsync(Document.FilePath);
    }

    public async Task<bool> SaveAsAsync()
    {
        CommitTextEdit();
        var path = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Save As", Document.DisplayName + ".pdf", DefaultFolder, FileFilter.Pdf);
        return path != null && await SaveToAsync(path);
    }

    private async Task<bool> SaveToAsync(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).IsReadOnly) { Ui.Info("Read-only file", "This file is read-only. Use Save As to save a copy."); return false; }
            StatusText.Text = "Saving…";
            // Large documents save on a background thread; the view keeps scrolling (gate priority keeps it responsive).
            await Task.Run(() => Document.Save(path));
            RecoveryService.Clear(Document);
            AppServices.Recents.Touch(path, AppServices.Settings.RecentFilesLimit, View.CurrentPage);
            await AppServices.Finder.NotifyExportedAsync(new[] { path });
            StatusText.Text = "";
            SetStatus("Saved");
            return true;
        }
        catch (Exception ex) { StatusText.Text = ""; Ui.Message("Couldn't save", ex.Message); return false; }
    }

    private void Print() => PrintWindow.Show(Window.GetWindow(this), Document, View.CurrentPage, SelectedPages);

    private void ShowExportMenu(FrameworkElement anchor)
    {
        var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Item(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        Item("Save As…", () => _ = SaveAsAsync());
        Item("Save a copy…", async () =>
        {
            var p = await AppServices.Dialogs.SaveAsync(Window.GetWindow(this), "Save a copy", Document.DisplayName + " copy.pdf", DefaultFolder, FileFilter.Pdf);
            if (p != null) { await Task.Run(() => Document.Save(p, new SaveOptions { BecomeDocumentPath = false })); await AppServices.Finder.NotifyExportedAsync(new[] { p }); SetStatus("Copy saved"); }
        });
        m.Items.Add(new Separator());
        foreach (var id in new[] { "pdf-to-word", "pdf-to-excel", "pdf-to-ppt", "pdf-to-images", "pdf-to-text", "extract-images", "compress" })
        { var t = ToolCatalog.Get(id); Item(t.Title + "…", () => _ = _main.Tools.RunAsync(id)); }
        m.Items.Add(new Separator());
        if (Document.FilePath != null)
        {
            Item($"Show in {AppServices.Finder.Label}", () => _ = AppServices.Finder.RevealAsync(Document.FilePath));
            Item("Copy file", () => Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { Document.FilePath }));
            Item("Email…", () => { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mailto:?subject=" + Uri.EscapeDataString(Document.DisplayName)) { UseShellExecute = true }); Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { Document.FilePath }); SetStatus("The file is on the clipboard — paste it into your email."); } catch { } });
            Item("Finder colour tags…", EditTags);
        }
        Item("Properties…", () => _ = _main.Tools.RunAsync("metadata"));
        m.IsOpen = true;
    }

    private void EditTags()
    {
        var path = Document.FilePath!;
        var current = FinderService.ReadTags(path);
        var f = new FormDialog("Finder tags", "Colour tags are stored with the file (NTFS) and shown by Finder for Windows.", "Save");
        foreach (var c in new[] { "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Grey" }) f.Check(c, c, current.Contains(c, StringComparer.OrdinalIgnoreCase));
        f.TextField("custom", "Other tags (comma separated)", string.Join(", ", current.Where(t => !new[] { "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Grey", "Gray" }.Contains(t, StringComparer.OrdinalIgnoreCase))));
        if (!f.Show()) return;
        var tags = new[] { "Red", "Orange", "Yellow", "Green", "Blue", "Purple", "Grey" }.Where(f.Bool).Concat(f.Str("custom").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        FinderService.WriteTags(path, tags);
    }

    // ------------------------------------------------------------------ search

    private readonly List<SearchHit> _searchHits = new();
    private int _searchIndex = -1;
    private CancellationTokenSource? _searchCts;

    private void OpenSearch()
    {
        SearchBar.Visibility = Visibility.Visible;
        if (!string.IsNullOrEmpty(_selectedText) && _selectedText!.Length < 80) SearchBox.Text = _selectedText;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchClose_Click(object s, RoutedEventArgs e) { SearchBar.Visibility = Visibility.Collapsed; _searchCts?.Cancel(); _searchHits.Clear(); SearchCount.Text = ""; View.InvalidateOverlay(); View.Focus(); }
    private void SearchNext_Click(object s, RoutedEventArgs e) => StepSearch(+1);
    private void SearchPrev_Click(object s, RoutedEventArgs e) => StepSearch(-1);
    private void SearchOpt_Changed(object s, RoutedEventArgs e) => RunSearch();

    private void SearchBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { StepSearch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; }
        else if (e.Key == Key.Escape) SearchClose_Click(s, e);
    }

    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private void SearchBox_TextChanged(object s, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Tick -= DebounceTick;
        _searchDebounce.Tick += DebounceTick;
        _searchDebounce.Start();
    }
    private void DebounceTick(object? s, EventArgs e) { _searchDebounce.Stop(); RunSearch(); }

    /// <summary>Searches progressively from the current page, in the background; hits appear as they're found.</summary>
    private void RunSearch()
    {
        _searchCts?.Cancel();
        _searchHits.Clear(); _searchIndex = -1;
        View.InvalidateOverlay();
        var q = SearchBox.Text;
        if (q.Length < 1) { SearchCount.Text = ""; return; }
        var cts = _searchCts = new CancellationTokenSource();
        bool matchCase = SearchCase.IsChecked == true;
        int start = View.CurrentPage, n = Document.PageCount;
        SearchCount.Text = "…";
        Task.Run(() =>
        {
            var batch = new List<SearchHit>();
            for (int k = 0; k < n && !cts.IsCancellationRequested; k++)
            {
                int p = (start + k) % n;
                batch.AddRange(Document.Search(p, q, matchCase, false, GatePriority.Background));
                if (batch.Count > 0 && (k % 10 == 9 || k == n - 1 || _searchHits.Count == 0))
                {
                    var add = batch.ToList(); batch.Clear();
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (cts.IsCancellationRequested) return;
                        _searchHits.AddRange(add);
                        _searchHits.Sort((a, b) => a.PageIndex != b.PageIndex ? a.PageIndex.CompareTo(b.PageIndex) : a.CharIndex.CompareTo(b.CharIndex));
                        if (_searchIndex < 0) { _searchIndex = _searchHits.FindIndex(h => h.PageIndex >= start); if (_searchIndex < 0) _searchIndex = 0; ShowHit(); }
                        SearchCount.Text = $"{_searchIndex + 1} of {_searchHits.Count}";
                        View.InvalidateOverlay();
                    });
                }
            }
            Dispatcher.BeginInvoke(() => { if (!cts.IsCancellationRequested && _searchHits.Count == 0) SearchCount.Text = "No results"; });
        }, cts.Token);
    }

    private void StepSearch(int dir)
    {
        if (_searchHits.Count == 0) { RunSearch(); return; }
        _searchIndex = (_searchIndex + dir + _searchHits.Count) % _searchHits.Count;
        SearchCount.Text = $"{_searchIndex + 1} of {_searchHits.Count}";
        ShowHit();
        View.InvalidateOverlay();
    }

    private void ShowHit()
    {
        if (_searchIndex < 0 || _searchIndex >= _searchHits.Count) return;
        var h = _searchHits[_searchIndex];
        if (h.Rects.Count == 0) { View.ScrollToPage(h.PageIndex); return; }
        var (x, y, w, hh) = Document.GetGeometry(h.PageIndex).ToDisplay(h.Rects[0]);
        View.BringIntoView(h.PageIndex, new Rect(x, y, w, hh));
    }
}
