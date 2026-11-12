using System.Windows;
using System.Windows.Media;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using PdfStudio.ViewModels;

namespace PdfStudio.Services;

public enum SuiteCategory { Workflows, Organise, Optimise, Convert, Edit, Security, Intelligence }

[Flags]
public enum SuiteInput { None = 0, Pdf = 1, Image = 2, Office = 4, Html = 8, Any = Pdf | Image | Office | Html }

/// <summary>Where a tool was launched from and with what.</summary>
public sealed record ToolLaunch(MainWindow Main, IReadOnlyList<string> Files, DocumentTab? Current);

/// <summary>One entry of the central tool registry (stable id, category, search terms, capabilities, entry point).</summary>
public sealed record SuiteTool
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required SuiteCategory Category { get; init; }
    public required string Description { get; init; }
    public required string Glyph { get; init; }
    /// <summary>Optional short format badge drawn on the icon tile (e.g. "DOCX").</summary>
    public string? Badge { get; init; }
    public string[] Keywords { get; init; } = Array.Empty<string>();
    public SuiteInput Inputs { get; init; } = SuiteInput.Pdf;
    public bool Multiple { get; init; }
    public bool Ai { get; init; }
    /// <summary>Uses the open document directly (interactive editing modes).</summary>
    public bool Interactive { get; init; }
    /// <summary>The matching workflow step, if the tool can be part of a workflow.</summary>
    public string? WorkflowStep { get; init; }
    public required Func<ToolLaunch, Task> Launch { get; init; }

    public Color Accent => ToolSuite.CategoryColor(Category);
}

/// <summary>
/// The i ♡ tools registry. It powers the dashboard, search, filters, favourites, recents, workflow creation and
/// contextual recommendations. Entries are plain records: nothing loads until a tool is launched.
/// </summary>
public static class ToolSuite
{
    public static string CategoryName(SuiteCategory c) => c switch
    {
        SuiteCategory.Workflows => "Workflows", SuiteCategory.Organise => "Organise PDF", SuiteCategory.Optimise => "Optimise PDF",
        SuiteCategory.Convert => "Convert PDF", SuiteCategory.Edit => "Edit PDF", SuiteCategory.Security => "PDF Security", _ => "PDF Intelligence",
    };

    public static Color CategoryColor(SuiteCategory c) => c switch
    {
        SuiteCategory.Organise => Color.FromRgb(0xF2, 0x6B, 0x4F),
        SuiteCategory.Optimise => Color.FromRgb(0x2E, 0xB0, 0x7A),
        SuiteCategory.Convert => Color.FromRgb(0x2F, 0x7B, 0xF0),
        SuiteCategory.Edit => Color.FromRgb(0xB0, 0x5C, 0xD6),
        SuiteCategory.Security => Color.FromRgb(0x3D, 0x5F, 0xA8),
        SuiteCategory.Intelligence => Color.FromRgb(0x7C, 0x4D, 0xFF),
        _ => Color.FromRgb(0xF0, 0x8A, 0x4B),
    };

    private static Task Host(ToolLaunch l, string id) { Dialogs.ToolHost.Open(l, id); return Task.CompletedTask; }

    /// <summary>Opens the given file (or keeps the current document), then runs an existing in-document tool.</summary>
    private static async Task InDocument(ToolLaunch l, Func<MainWindow, Task> run)
    {
        var pdf = l.Files.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        if (pdf != null) await l.Main.OpenFilesAsync(new[] { pdf });
        else if (l.Current != null) l.Main.Select(l.Current);
        await run(l.Main);
    }

    private static Task Runner(ToolLaunch l, string toolRunnerId) => InDocument(l, m => m.Tools.RunAsync(toolRunnerId));
    private static Task Mode(ToolLaunch l, DocumentMode mode) => InDocument(l, async m =>
    {
        if (m.CurrentDocument == null)
        {
            var files = await AppServices.Dialogs.OpenAsync(m, "Choose a PDF", false, FileFilter.Pdf);
            if (files.Length == 0) return;
            await m.OpenFilesAsync(files);
        }
        m.CurrentView?.SetMode(mode);
    });

    public static readonly IReadOnlyList<SuiteTool> All = new List<SuiteTool>
    {
        // ---------------------------------------------------------------- Organise
        new() { Id = "merge", Title = "Merge PDF", Category = SuiteCategory.Organise, Glyph = "", Multiple = true, WorkflowStep = "merge",
                Description = "Combine PDFs in the order you want, whole files or chosen page ranges.", Keywords = new[] { "combine", "join", "append", "together" }, Launch = l => Host(l, "merge") },
        new() { Id = "split", Title = "Split PDF", Category = SuiteCategory.Organise, Glyph = "", WorkflowStep = "split",
                Description = "Split by page ranges, into groups of pages or one file per page; export as files or ZIP.", Keywords = new[] { "separate", "divide", "extract", "pages" }, Launch = l => Host(l, "split") },
        new() { Id = "organise", Title = "Organise PDF", Category = SuiteCategory.Organise, Glyph = "", Interactive = true,
                Description = "Reorder, insert, duplicate, rotate, extract and delete pages in the thumbnail grid. Drop PDFs between pages.", Keywords = new[] { "organize", "reorder", "sort", "pages", "delete", "insert", "thumbnail" }, Launch = l => Mode(l, DocumentMode.Pages) },
        new() { Id = "rotate", Title = "Rotate PDF", Category = SuiteCategory.Organise, Glyph = "", Multiple = true, WorkflowStep = "rotate",
                Description = "Rotate pages by 90°, 180° or 270° — selected pages, whole documents, or many PDFs at once.", Keywords = new[] { "turn", "orientation", "landscape", "portrait" }, Launch = l => Host(l, "rotate") },
        new() { Id = "page-numbers", Title = "Page Numbers", Category = SuiteCategory.Organise, Glyph = "", Badge = "123", WorkflowStep = "page-numbers",
                Description = "Add page numbers: position, font, colour, size, start number, style and excluded pages — with preview.", Keywords = new[] { "numbering", "pagination", "footer", "header" }, Launch = l => Host(l, "page-numbers") },

        // ---------------------------------------------------------------- Optimise
        new() { Id = "compress", Title = "Compress PDF", Category = SuiteCategory.Optimise, Glyph = "", Multiple = true, WorkflowStep = "compress",
                Description = "Reduce file size on this PC: Extreme, Recommended, Low or custom — with size estimates.", Keywords = new[] { "reduce", "shrink", "smaller", "size", "optimize", "optimise", "email" }, Launch = l => Host(l, "compress") },
        new() { Id = "repair", Title = "Repair PDF", Category = SuiteCategory.Optimise, Glyph = "", Multiple = true, WorkflowStep = "repair",
                Description = "Rebuild damaged or corrupt PDFs and recover pages, text and images — with a clear report.", Keywords = new[] { "fix", "corrupt", "damaged", "broken", "recover" }, Launch = l => Host(l, "repair") },
        new() { Id = "pdfa", Title = "PDF to PDF/A", Category = SuiteCategory.Optimise, Glyph = "", Badge = "A", Multiple = true, WorkflowStep = "pdfa",
                Description = "Convert to PDF/A for long-term archiving, then validate the result.", Keywords = new[] { "archive", "archival", "iso", "pdfa", "long-term" }, Launch = l => Host(l, "pdfa") },

        // ---------------------------------------------------------------- Convert
        new() { Id = "pdf-to-word", Title = "PDF to Word", Category = SuiteCategory.Convert, Glyph = "", Badge = "DOCX", Multiple = true, WorkflowStep = "to-word",
                Description = "Editable Word documents, in Editable Document or Preserve Layout mode. Scans are recognised with OCR.", Keywords = new[] { "word", "docx", "doc", "editable", "convert" }, Launch = l => Host(l, "pdf-to-word") },
        new() { Id = "pdf-to-ppt", Title = "PDF to PowerPoint", Category = SuiteCategory.Convert, Glyph = "", Badge = "PPTX", Multiple = true, WorkflowStep = "to-pptx",
                Description = "Turn pages into slides with editable text boxes and images, or exact page pictures.", Keywords = new[] { "powerpoint", "pptx", "ppt", "slides", "presentation" }, Launch = l => Host(l, "pdf-to-ppt") },
        new() { Id = "pdf-to-excel", Title = "PDF to Excel", Category = SuiteCategory.Convert, Glyph = "", Badge = "XLSX", Multiple = true, WorkflowStep = "to-excel",
                Description = "Detect tables and pull them into editable worksheets. OCR for scanned tables.", Keywords = new[] { "excel", "xlsx", "spreadsheet", "table", "data" }, Launch = l => Host(l, "pdf-to-excel") },
        new() { Id = "word-to-pdf", Title = "Word to PDF", Category = SuiteCategory.Convert, Glyph = "", Badge = "PDF", Inputs = SuiteInput.Office, Multiple = true, WorkflowStep = "office-to-pdf",
                Description = "Convert DOC and DOCX with their layout, fonts and images.", Keywords = new[] { "word", "docx", "doc", "convert" }, Launch = l => Host(l, "word-to-pdf") },
        new() { Id = "ppt-to-pdf", Title = "PowerPoint to PDF", Category = SuiteCategory.Convert, Glyph = "", Badge = "PDF", Inputs = SuiteInput.Office, Multiple = true, WorkflowStep = "office-to-pdf",
                Description = "Convert PPT and PPTX — all slides or selected ones.", Keywords = new[] { "powerpoint", "pptx", "ppt", "slides" }, Launch = l => Host(l, "ppt-to-pdf") },
        new() { Id = "excel-to-pdf", Title = "Excel to PDF", Category = SuiteCategory.Convert, Glyph = "", Badge = "PDF", Inputs = SuiteInput.Office, Multiple = true, WorkflowStep = "office-to-pdf",
                Description = "Convert XLS and XLSX — whole workbooks or chosen sheets, with orientation and fit-to-width.", Keywords = new[] { "excel", "xlsx", "spreadsheet", "sheet" }, Launch = l => Host(l, "excel-to-pdf") },
        new() { Id = "pdf-to-jpg", Title = "PDF to JPG", Category = SuiteCategory.Convert, Glyph = "", Badge = "JPG", Multiple = true, WorkflowStep = "to-images",
                Description = "Render every page as an image, or extract the original images embedded in the PDF.", Keywords = new[] { "images", "image", "jpg", "jpeg", "png", "picture", "photo", "extract", "export" }, Launch = l => Host(l, "pdf-to-jpg") },
        new() { Id = "jpg-to-pdf", Title = "JPG to PDF", Category = SuiteCategory.Convert, Glyph = "", Badge = "PDF", Inputs = SuiteInput.Image, Multiple = true, WorkflowStep = "images-to-pdf",
                Description = "Combine images into one PDF: order, page size, orientation, margins, fit or fill.", Keywords = new[] { "images", "image", "jpg", "jpeg", "png", "photo", "picture", "scan" }, Launch = l => Host(l, "jpg-to-pdf") },
        new() { Id = "html-to-pdf", Title = "HTML to PDF", Category = SuiteCategory.Convert, Glyph = "", Badge = "HTML", Inputs = SuiteInput.Html,
                Description = "Convert a web page or local HTML file with your choice of paper size and margins.", Keywords = new[] { "web", "webpage", "url", "website", "html", "browser" }, Launch = l => Host(l, "html-to-pdf") },
        new() { Id = "pdf-to-markdown", Title = "PDF to Markdown", Category = SuiteCategory.Convert, Glyph = "", Badge = "MD", Multiple = true, WorkflowStep = "to-markdown",
                Description = "Markdown with headings, lists, tables and links — for notes, docs and AI tools.", Keywords = new[] { "markdown", "md", "text", "notes", "llm" }, Launch = l => Host(l, "pdf-to-markdown") },

        // ---------------------------------------------------------------- Edit
        new() { Id = "edit", Title = "Edit PDF", Category = SuiteCategory.Edit, Glyph = "", Interactive = true,
                Description = "Edit existing text and images, add text, images, shapes, drawings, links and annotations.", Keywords = new[] { "edit", "text", "images", "image", "change", "annotate", "draw", "shapes", "link" }, Launch = l => Mode(l, DocumentMode.Edit) },
        new() { Id = "watermark", Title = "Watermark", Category = SuiteCategory.Edit, Glyph = "", Multiple = true, WorkflowStep = "watermark",
                Description = "Stamp text or an image over pages: opacity, position, rotation, font and colour — with preview.", Keywords = new[] { "stamp", "confidential", "draft", "logo" }, Launch = l => Host(l, "watermark") },
        new() { Id = "crop", Title = "Crop PDF", Category = SuiteCategory.Edit, Glyph = "", Interactive = true,
                Description = "Crop margins or a selected area on one page, selected pages or the whole document.", Keywords = new[] { "trim", "margins", "cut" }, Launch = l => InDocument(l, async m =>
                {
                    if (m.CurrentView == null) { var f = await AppServices.Dialogs.OpenAsync(m, "Choose a PDF", false, FileFilter.Pdf); if (f.Length == 0) return; await m.OpenFilesAsync(f); }
                    if (m.CurrentView is { } v) Dialogs.PageCropWindow.Show(m, v);
                }) },
        new() { Id = "forms", Title = "PDF Forms", Category = SuiteCategory.Edit, Glyph = "", Badge = "Ab", Interactive = true,
                Description = "Fill forms, detect fields automatically, or add text fields, check boxes, radio buttons and drop-downs.", Keywords = new[] { "form", "fill", "fillable", "field", "checkbox", "dropdown", "interactive" }, Launch = l => Mode(l, DocumentMode.Forms) },
        new() { Id = "compare", Title = "Compare PDF", Category = SuiteCategory.Edit, Glyph = "", Inputs = SuiteInput.Pdf, Multiple = true,
                Description = "Side by side with synchronised scrolling; text and visual changes highlighted; export a report.", Keywords = new[] { "diff", "difference", "versions", "changes" }, Launch = l => PdfStudio.CompareLauncher.LaunchAsync(l) },

        // ---------------------------------------------------------------- Security
        new() { Id = "unlock", Title = "Unlock PDF", Category = SuiteCategory.Security, Glyph = "", Multiple = true, WorkflowStep = "unlock",
                Description = "Remove password protection from PDFs you're allowed to change — you need the password.", Keywords = new[] { "password", "decrypt", "remove", "security" }, Launch = l => Host(l, "unlock") },
        new() { Id = "protect", Title = "Protect PDF", Category = SuiteCategory.Security, Glyph = "", Multiple = true, WorkflowStep = "protect",
                Description = "Encrypt with a password (AES-256) and choose what others may do.", Keywords = new[] { "password", "encrypt", "lock", "security", "permissions" }, Launch = l => Host(l, "protect") },
        new() { Id = "sign", Title = "Sign PDF", Category = SuiteCategory.Security, Glyph = "", Interactive = true,
                Description = "Draw, type or import your signature, save it securely for reuse, then place and resize it.", Keywords = new[] { "signature", "sign", "esign", "initials" }, Launch = l => Mode(l, DocumentMode.Sign) },
        new() { Id = "redact", Title = "Redact PDF", Category = SuiteCategory.Security, Glyph = "", Interactive = true,
                Description = "Permanently remove text, areas and images. Saves a separate redacted copy by default.", Keywords = new[] { "black out", "censor", "hide", "remove", "privacy", "images" }, Launch = l => Mode(l, DocumentMode.Redact) },

        // ---------------------------------------------------------------- Intelligence
        new() { Id = "scan", Title = "Scan to PDF", Category = SuiteCategory.Intelligence, Glyph = "", Inputs = SuiteInput.Image, Multiple = true,
                Description = "Scan from a flatbed or document feeder, or import phone photos, into one PDF — optional OCR.", Keywords = new[] { "scanner", "camera", "phone", "photo", "images", "feeder" }, Launch = l => { Dialogs.ScanWindow.Open(l); return Task.CompletedTask; } },
        new() { Id = "ocr", Title = "OCR PDF", Category = SuiteCategory.Intelligence, Glyph = "", Badge = "OCR", Multiple = true, WorkflowStep = "ocr",
                Description = "Make scans searchable and selectable, or export the text and editable Word documents. Offline.", Keywords = new[] { "recognise", "recognize", "scan", "text", "searchable", "word" }, Launch = l => Host(l, "ocr") },
        new() { Id = "summarise", Title = "AI Summarizer", Category = SuiteCategory.Intelligence, Glyph = "", Ai = true, Interactive = true,
                Description = "Short, detailed, key-point, executive or page-by-page summaries with your OpenAI key.", Keywords = new[] { "summary", "summarise", "summarize", "ai", "copilot", "key points" }, Launch = l => Runner(l, "summarise") },
        new() { Id = "translate", Title = "Translate PDF", Category = SuiteCategory.Intelligence, Glyph = "", Ai = true, Interactive = true,
                Description = "Translate whole documents or selected pages to Word or PDF, then compare with the original.", Keywords = new[] { "language", "translation", "ai", "word" }, Launch = l => Runner(l, "translate") },
    };

    public static SuiteTool? Find(string id) => All.FirstOrDefault(t => t.Id == id);

    // ------------------------------------------------------------------ search

    private static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image"] = new[] { "images", "jpg", "png", "picture", "photo" }, ["images"] = new[] { "image", "jpg", "png", "picture", "photo" },
        ["picture"] = new[] { "image" }, ["photo"] = new[] { "image" }, ["doc"] = new[] { "word" }, ["docx"] = new[] { "word" },
        ["smaller"] = new[] { "compress" }, ["shrink"] = new[] { "compress" }, ["password"] = new[] { "protect", "unlock" },
        ["organize"] = new[] { "organise" }, ["optimize"] = new[] { "optimise", "compress" }, ["pptx"] = new[] { "powerpoint" }, ["xlsx"] = new[] { "excel" },
    };

    /// <summary>Ranked search over titles, descriptions and keywords (with synonyms).</summary>
    public static IReadOnlyList<SuiteTool> Search(string query)
    {
        var terms = query.ToLowerInvariant().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return All;
        int Score(SuiteTool t)
        {
            int total = 0;
            foreach (var term in terms)
            {
                var alts = new[] { term }.Concat(Synonyms.TryGetValue(term, out var s) ? s : Array.Empty<string>());
                int best = 0;
                foreach (var a in alts)
                {
                    if (t.Title.Contains(a, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, t.Title.StartsWith(a, StringComparison.OrdinalIgnoreCase) ? 100 : 80);
                    if (t.Keywords.Any(k => k.StartsWith(a, StringComparison.OrdinalIgnoreCase))) best = Math.Max(best, 60);
                    if (t.Description.Contains(a, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 30);
                    if (t.Id.Contains(a, StringComparison.OrdinalIgnoreCase)) best = Math.Max(best, 50);
                }
                if (best == 0) return 0; // every term must match something
                total += best;
            }
            return total;
        }
        return All.Select(t => (t, s: Score(t))).Where(x => x.s > 0).OrderByDescending(x => x.s).ThenBy(x => All.ToList().IndexOf(x.t)).Select(x => x.t).ToList();
    }

    // ------------------------------------------------------------------ favourites & recents

    public static bool IsFavourite(string id) => AppServices.Settings.FavouriteSuiteTools.Contains(id);

    public static void ToggleFavourite(string id)
    {
        var l = AppServices.Settings.FavouriteSuiteTools;
        if (!l.Remove(id)) l.Add(id);
        AppServices.Settings.Save();
    }

    public static IEnumerable<SuiteTool> Recent => AppServices.Settings.RecentSuiteTools.Select(Find).OfType<SuiteTool>();

    public static async Task LaunchAsync(SuiteTool tool, ToolLaunch launch)
    {
        var r = AppServices.Settings.RecentSuiteTools;
        r.Remove(tool.Id); r.Insert(0, tool.Id);
        if (r.Count > 8) r.RemoveRange(8, r.Count - 8);
        try { AppServices.Settings.Save(); } catch { }
        try { await tool.Launch(launch); }
        catch (Exception ex) { Dialogs.Ui.Error(tool.Title, ex); }
    }

    // ------------------------------------------------------------------ contextual recommendations

    public sealed record Recommendation(SuiteTool Tool, string Reason);

    /// <summary>
    /// Lightweight local inspection of the open document (first few pages only, background priority): scanned pages →
    /// OCR, image-heavy → Compress, selected pages → Split/Extract, form fields → Forms, encrypted → Unlock.
    /// </summary>
    public static async Task<List<Recommendation>> RecommendAsync(DocumentTab tab, IReadOnlyCollection<int> selectedPages, bool imageSelected, CancellationToken ct)
    {
        var doc = tab.Document;
        var list = new List<Recommendation>();
        void Add(string id, string reason) { if (Find(id) is { } t && list.All(r => r.Tool.Id != id)) list.Add(new(t, reason)); }
        if (selectedPages.Count > 0 && selectedPages.Count < doc.PageCount) Add("split", $"Extract the {selectedPages.Count} selected page(s) to a new PDF");
        if (imageSelected) Add("pdf-to-jpg", "Export the selected image in its original quality");
        await Task.Run(() =>
        {
            int sample = Math.Min(doc.PageCount, 4);
            int scanned = 0, images = 0;
            for (int p = 0; p < sample && !ct.IsCancellationRequested; p++)
            {
                try
                {
                    if (!SearchableLayer.PageHasText(doc, p)) scanned++;
                    images += Core.Editing.ImageEditor.GetImages(doc, p).Count(i => i.PixelWidth > 600);
                }
                catch { }
            }
            if (scanned > 0) Add("ocr", scanned == sample ? "This looks like a scanned document: make it searchable" : "Some pages are scans without text");
            long perPage = doc.FileSize / Math.Max(1, doc.PageCount);
            if (perPage > 250_000 || images >= sample && doc.FileSize > 2_000_000) Add("compress", $"Image-heavy ({doc.FileSize / 1048576.0:0.#} MB): compress for sharing");
            if (doc.HasForms) Add("forms", "This document has form fields to fill");
            if (doc.IsEncrypted) Add("unlock", "This document is password-protected");
            if (doc.PageCount > 40) Add("split", $"{doc.PageCount} pages: split into smaller files");
        }, ct);
        if (list.Count < 3) Add("compress", "Make a smaller copy for email");
        if (list.Count < 3) Add("pdf-to-word", "Edit the content in Word");
        return list.Take(4).ToList();
    }
}
