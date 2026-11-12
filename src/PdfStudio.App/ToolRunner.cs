using System.Windows;
using PdfStudio.Core.AI;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Services;
using PdfStudio.Core.Tools;
using PdfStudio.Dialogs;
using PdfStudio.Services;
using PdfStudio.ViewModels;
using PdfStudio.Views;

namespace PdfStudio;

/// <summary>Runs tools: shows their options, then does the work as a cancellable background task.</summary>
public sealed class ToolRunner
{
    private readonly MainWindow _main;
    public ToolRunner(MainWindow main) => _main = main;

    private DocumentTab? Doc => _main.CurrentDocument;
    private DocumentView? View => _main.CurrentView;
    private Window W => _main;
    private static AppSettings S => AppServices.Settings;
    public static bool IsImage(string ext) => ext is ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".bmp" or ".gif" or ".webp" or ".heic";

    public async Task OpenAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(W, "Open", true, FileFilter.Pdf, FileFilter.Images, FileFilter.Office, FileFilter.All);
        await _main.OpenFilesAsync(files);
    }

    private string DefaultFolder(PdfDocument? d = null)
        => (d ?? Doc?.Document)?.FilePath is { } p ? System.IO.Path.GetDirectoryName(p)! : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private async Task<DocumentTab?> RequireDocumentAsync()
    {
        if (Doc != null) return Doc;
        var files = await AppServices.Dialogs.OpenAsync(W, "Choose a PDF", false, FileFilter.Pdf);
        if (files.Length == 0) return null;
        await _main.OpenFilesAsync(files);
        return Doc;
    }

    /// <summary>A path the original is never overwritten with (for tools that write new files).</summary>
    private async Task<string?> SaveTarget(string title, string suggested, params FileFilter[] filters)
        => await AppServices.Dialogs.SaveAsync(W, title, suggested, DefaultFolder(), filters);

    private BackgroundTask Run(string title, string kind, Func<BackgroundTask, Task> work) => AppServices.Tasks.Run(title, kind, work);

    private static async Task Done(BackgroundTask t, params string[] outputs)
    {
        await Application.Current.Dispatcher.InvokeAsync(() => { foreach (var o in outputs) t.Outputs.Add(o); });
        await AppServices.Finder.NotifyExportedAsync(outputs.Where(File.Exists));
    }

    /// <summary>Saves the current document to a temp file if it has unsaved edits, so file-based tools include them.</summary>
    private static string SourcePath(PdfDocument d)
    {
        if (d.FilePath != null && !d.IsDirty) return d.FilePath;
        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-" + Guid.NewGuid().ToString("N") + ".pdf");
        d.Save(tmp, new SaveOptions { BecomeDocumentPath = false });
        return tmp;
    }

    public async Task RunAsync(string id)
    {
        try { await RunCoreAsync(id); }
        catch (Exception ex) { Ui.Error("Something went wrong", ex); }
    }

    private async Task RunCoreAsync(string id)
    {
        var def = ToolCatalog.All.FirstOrDefault(t => t.Id == id);
        if (def?.NeedsDocument == true && await RequireDocumentAsync() == null) return;
        var v = View;
        switch (id)
        {
            case "edit-text": case "edit-images": v!.SetMode(DocumentMode.Edit); break;
            case "annotate": case "comment": case "draw": case "redline": v!.SetMode(DocumentMode.Annotate); break;
            case "sign": v!.SetMode(DocumentMode.Sign); break;
            case "forms": v!.SetMode(DocumentMode.Forms); break;
            case "pages": v!.SetMode(DocumentMode.Pages); break;
            case "redact": v!.SetMode(DocumentMode.Redact); break;
            case "measure": v!.SetMode(DocumentMode.Measure); break;
            case "resize": PageResize(); break;
            case "ocr": await OcrAsync(); break;
            case "compress": await CompressAsync(); break;
            case "merge": await MergeAsync(); break;
            case "compare": await CompareAsync(); break;
            case "page-numbers": PageNumbers(); break;
            case "split": await SplitAsync(); break;
            case "extract": await ExtractPagesAsync(); break;
            case "blank": BlankPdf(); break;
            case "password": await PasswordAsync(); break;
            case "watermark": await WatermarkAsync(); break;
            case "metadata": await MetadataAsync(); break;
            case "images-to-pdf": await ImagesToPdfAsync(); break;
            case "word-to-pdf": await OfficeToPdfAsync("Word to PDF", FileFilter.Word with { Extensions = new[] { "doc", "docx", "rtf", "odt", "txt" } }); break;
            case "excel-to-pdf": await OfficeToPdfAsync("Spreadsheet to PDF", FileFilter.Excel with { Extensions = new[] { "xls", "xlsx", "csv", "ods" } }); break;
            case "ppt-to-pdf": await OfficeToPdfAsync("PowerPoint to PDF", FileFilter.PowerPoint with { Extensions = new[] { "ppt", "pptx", "odp" } }); break;
            case "pdf-to-images": await PdfToImagesAsync(); break;
            case "extract-images": ExtractImagesWindow.Show(W, Doc!.Document); break;
            case "pdf-to-text": await ConvertAsync("PDF to Text", "txt", FileFilter.Text); break;
            case "pdf-to-word": await PdfToWordAsync(); break;
            case "pdf-to-excel": await ConvertAsync("PDF to Excel", "xlsx", FileFilter.Excel); break;
            case "pdf-to-ppt": await ConvertAsync("PDF to PowerPoint", "pptx", FileFilter.PowerPoint); break;
            case "copilot": OpenCopilot(null); break;
            case "summarise": OpenCopilot("summary"); break;
            case "key-info": OpenCopilot("key-info"); break;
            case "study-notes": OpenCopilot("study-notes"); break;
            case "ai-word": OpenCopilot("word-report"); break;
            case "translate": await TranslateAsync(); break;
            case "ai-transcribe": await TranscribeAsync(); break;
            case "presentation": await PresentationAsync(); break;
            case "ai-compare": await AiCompareAsync(); break;
            default: Ui.Info(def?.Title ?? id, "This tool isn't available."); break;
        }
    }

    // ------------------------------------------------------------------ organise & optimise

    private async Task CompressAsync()
    {
        var d = Doc!.Document;
        var src = await Task.Run(() => SourcePath(d));
        var f = new FormDialog("Compress PDF", $"{d.DisplayName} · {Fmt(new FileInfo(src).Length)}. The original is never changed — a new file is written.", "Compress");
        f.Radio("level", "Compression", new (string, string, string?)[]
        {
            ("Extreme", "Extreme compression", "Smallest file. Images 96 dpi, stronger JPEG compression."),
            ("Recommended", "Recommended compression", "Good quality, much smaller. Images 150 dpi."),
            ("Low", "Low compression", "Minimal quality loss. Only very large images are reduced."),
            ("Custom", "Custom", "Choose the settings below."),
        }, S.CompressionDefault);
        f.Section("Custom settings");
        f.Number("dpi", "Maximum image resolution (dpi)", 150, 36, 600);
        f.Number("quality", "JPEG quality (1–100)", 72, 10, 100);
        f.Check("gray", "Convert images to greyscale", false);
        f.Check("meta", "Remove document metadata (title, author, XMP)", S.CompressionRemoveMetadata);
        if (d.SignatureCount > 0) f.Note("⚠ This document is digitally signed. Compressing it creates a new file whose signatures will no longer be valid.");
        f.Note("Estimating sizes from trial compressions…");
        var estimateText = Ui.Text("", 12.5, secondary: true);
        f.Element(estimateText);
        var cts = new CancellationTokenSource();
        _ = Task.Run(() => PdfCompressor.Estimate(src, new[] { CompressionSettings.Extreme, CompressionSettings.Recommended, CompressionSettings.Low }, d.Password, null, cts.Token), cts.Token)
            .ContinueWith(t => Application.Current.Dispatcher.Invoke(() =>
            {
                if (t.IsCompletedSuccessfully)
                    estimateText.Text = "Estimated size (from real trial compressions of sample images):\n" + string.Join("\n", t.Result.Select(e => $"  {e.Level}: ≈ {Fmt(e.EstimatedBytes)}  ({e.ReductionPercent:0}% smaller{(e.ImagesAffected == 0 ? ", nothing to compress" : "")})"));
                else if (!t.IsCanceled) estimateText.Text = "Couldn't estimate: " + t.Exception?.GetBaseException().Message;
            }));
        bool ok = f.Show();
        cts.Cancel();
        if (!ok) return;
        var level = f.Str("level");
        S.CompressionDefault = level; S.CompressionRemoveMetadata = f.Bool("meta"); S.Save();
        var settings = level == "Custom"
            ? new CompressionSettings { Level = CompressionPreset.Custom, MaxImageDpi = (int)f.Num("dpi", 150), JpegQuality = (int)f.Num("quality", 72), Grayscale = f.Bool("gray"), RemoveMetadata = f.Bool("meta"), DownsampleThreshold = 1.15 }
            : CompressionSettings.For(Enum.Parse<CompressionPreset>(level)) with { Grayscale = f.Bool("gray"), RemoveMetadata = f.Bool("meta") };
        var outPath = await SaveTarget("Save compressed PDF", d.DisplayName + S.CompressedSuffix + ".pdf", FileFilter.Pdf);
        if (outPath == null) return;
        if (string.Equals(outPath, d.FilePath, StringComparison.OrdinalIgnoreCase)) { Ui.Info("Choose another name", "To keep your original safe, compression always writes a new file."); return; }
        Run("Compress " + d.DisplayName, "compress", async t =>
        {
            var r = await Task.Run(() => PdfCompressor.Compress(src, outPath, settings, d.Password, new Progress<CompressionProgress>(p => t.Report(p.PageCount == 0 ? double.NaN : (double)p.Page / p.PageCount, $"{p.Stage} — page {p.Page} of {p.PageCount}")), t.Token));
            t.Status = $"{Fmt(r.OriginalBytes)} → {Fmt(r.OutputBytes)} ({r.ReductionPercent:0}% smaller, {r.ImagesRecompressed} images recompressed)";
            await Done(t, outPath);
        });
    }

    private static string Fmt(long b) => b >= 1 << 30 ? $"{b / (double)(1 << 30):0.0} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0.0} MB" : $"{Math.Max(1, b / 1024)} KB";

    private async Task OcrAsync()
    {
        var d = Doc!.Document;
        var engine = AppServices.Ocr;
        if (engine == null)
        {
            Ui.Info("Recognise Text", "No offline OCR engine is available. Windows OCR needs an OCR language installed (Settings ▸ Time & language ▸ Language & region ▸ add a language with “Optical character recognition”), or install Tesseract OCR.");
            return;
        }
        var langs = engine.Languages;
        var f = new FormDialog("Recognise Text (OCR)", "Offline: runs on this PC. Makes scanned pages searchable and selectable.", "Recognise");
        f.Choice("pages", "Pages", new[] { "All pages", "Current page", "Pages without text" }, "Pages without text");
        f.Choice("lang", "Language", langs.Count > 0 ? langs : new[] { S.OcrLanguage }, langs.FirstOrDefault(l => l.Equals(S.OcrLanguage, StringComparison.OrdinalIgnoreCase)) ?? langs.FirstOrDefault());
        f.Check("deskew", "Straighten skewed scans", S.OcrDeskew);
        f.Radio("output", "Result", new (string, string, string?)[]
        {
            ("layer", "Add searchable text to this document", "Invisible text over the scan — the page looks the same."),
            ("word", "Export to editable Word document", "Real paragraphs, headings, lists and tables."),
            ("text", "Export to plain text", null),
        }, "layer");
        f.Radio("wordmode", "Word layout", new (string, string, string?)[]
        {
            ("flow", "Editable Document", "Natural paragraphs and headings that reflow."),
            ("layout", "Preserve Layout", "Text placed where it is on the page (still editable)."),
        }, S.WordPreserveLayoutDefault ? "layout" : "flow");
        f.Note($"Engine: {engine.Name}");
        if (!f.Show()) return;
        S.OcrLanguage = f.Str("lang"); S.OcrDeskew = f.Bool("deskew"); S.WordPreserveLayoutDefault = f.Str("wordmode") == "layout"; S.Save();
        string which = f.Str("pages"), output = f.Str("output"), lang = f.Str("lang");
        bool deskew = f.Bool("deskew");
        int current = View!.View.CurrentPage;
        string? target = null;
        if (output == "word") target = await SaveTarget("Save Word document", d.DisplayName + ".docx", FileFilter.Word);
        else if (output == "text") target = await SaveTarget("Save text", d.DisplayName + ".txt", FileFilter.Text);
        if (output != "layer" && target == null) return;
        Run("Recognise text — " + d.DisplayName, "ocr", async t =>
        {
            var pages = which == "Current page" ? new List<int> { current } : Enumerable.Range(0, d.PageCount).ToList();
            if (which == "Pages without text") pages = pages.Where(p => !SearchableLayer.PageHasText(d, p)).ToList();
            if (pages.Count == 0) { t.Status = "Every page already has text — nothing to recognise."; return; }
            var results = new Dictionary<int, OcrPageResult>();
            for (int k = 0; k < pages.Count; k++)
            {
                t.Token.ThrowIfCancellationRequested();
                t.Report(k / (double)pages.Count, $"Recognising page {pages[k] + 1} ({k + 1} of {pages.Count})");
                results[pages[k]] = await PageOcr.RecognizePageAsync(d, pages[k], engine, lang, deskew, S.OcrDpi, t.Token);
                d.MaybeRecycle(Core.Rendering.MemoryBudget.PdfiumRetainedBytes);
            }
            if (output == "layer")
            {
                int words = await Application.Current.Dispatcher.InvokeAsync(() => SearchableLayer.Apply(d, results));
                t.Status = $"{words} words added on {results.Count} page(s). Save to keep them.";
            }
            else if (output == "word")
            {
                var mode = S.WordPreserveLayoutDefault ? WordLayoutMode.PreserveLayout : WordLayoutMode.EditableFlow;
                var model = await PdfConverter.ToDocModelAsync(d, results.Keys.OrderBy(k => k).ToList(), new WordConversionOptions { Mode = mode }, null, results, null, t.Token);
                DocxWriter.Write(model, target!, mode);
                await Done(t, target!);
            }
            else
            {
                await File.WriteAllTextAsync(target!, string.Join("\n\f\n", results.OrderBy(r => r.Key).Select(r => r.Value.Text)), t.Token);
                await Done(t, target!);
            }
        });
    }

    private async Task MergeAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(W, "Choose PDFs to merge (in order)", true, FileFilter.Pdf);
        if (files.Length < 2) { if (files.Length == 1) Ui.Info("Merge PDFs", "Choose at least two files."); return; }
        var order = MergeOrderDialog(files.ToList());
        if (order == null) return;
        var outPath = await AppServices.Dialogs.SaveAsync(W, "Save merged PDF", "Merged.pdf", System.IO.Path.GetDirectoryName(order[0]), FileFilter.Pdf);
        if (outPath == null) return;
        Run("Merge PDFs", "merge", async t =>
        {
            await Task.Run(() => PageTools.Merge(order, outPath, new Progress<ExportProgress>(p => t.Report((double)p.Done / p.Total, $"Adding {p.CurrentFile}")), t.Token));
            await Done(t, outPath);
        });
    }

    private static List<string>? MergeOrderDialog(List<string> files)
    {
        var w = Ui.MakeWindow("Merge PDFs", 520);
        List<string>? result = null;
        var list = new System.Windows.Controls.ListBox { ItemsSource = files.Select(System.IO.Path.GetFileName).ToList(), Height = 240 };
        var root = new System.Windows.Controls.StackPanel { Margin = new Thickness(22) };
        root.Children.Add(Ui.Text("Merge PDFs", 17, true));
        root.Children.Add(Ui.Text("Arrange the order. Bookmarks and links of each file are kept where possible.", 12, secondary: true));
        root.Children.Add(list);
        var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        void Move(int d) { int i = list.SelectedIndex; if (i < 0 || i + d < 0 || i + d >= files.Count) return; (files[i], files[i + d]) = (files[i + d], files[i]); list.ItemsSource = files.Select(System.IO.Path.GetFileName).ToList(); list.SelectedIndex = i + d; }
        var up = Ui.Btn("Move up"); up.Margin = new Thickness(0); up.Click += (_, _) => Move(-1);
        var down = Ui.Btn("Move down"); down.Click += (_, _) => Move(1);
        var ok = Ui.Btn("Merge", true, true); ok.Click += (_, _) => { result = files; w.Close(); };
        var cancel = Ui.Btn("Cancel", isCancel: true); cancel.Click += (_, _) => w.Close();
        row.Children.Add(up); row.Children.Add(down); row.Children.Add(new System.Windows.Controls.Border { Width = 80 }); row.Children.Add(cancel); row.Children.Add(ok);
        root.Children.Add(row);
        w.Content = root;
        w.ShowDialog();
        return result;
    }

    private async Task CompareAsync()
    {
        var a = Doc?.Document;
        string? pathA = a?.FilePath;
        if (a == null)
        {
            var fa = await AppServices.Dialogs.OpenAsync(W, "Choose the first PDF", false, FileFilter.Pdf);
            if (fa.Length == 0) return;
            pathA = fa[0];
        }
        var fb = await AppServices.Dialogs.OpenAsync(W, "Choose the PDF to compare with", false, FileFilter.Pdf);
        if (fb.Length == 0) return;
        var docA = a ?? await _main.OpenWithPasswordAsync(pathA!);
        var docB = await _main.OpenWithPasswordAsync(fb[0]);
        if (docA == null || docB == null) return;
        CompareWindow.Show(W, docA, docB, ownsA: a == null);
    }

    private void PageNumbers()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Page Numbers", "Adds real text to each page (undoable).", "Add");
        f.Choice("fmt", "Format", new[] { "{n}", "Page {n}", "Page {n} of {N}", "{n} / {N}", "- {n} -" }, "Page {n} of {N}");
        f.Choice("pos", "Position", Enum.GetNames<StampPosition>(), nameof(StampPosition.BottomCenter));
        f.TextField("range", "Pages", "", "Leave empty for all pages, or e.g. 2-10");
        f.Number("start", "Start at", 1, 0, 100000);
        f.Number("size", "Font size", 10, 4, 72);
        f.Check("skip", "Skip the first page (cover)", false);
        if (!f.Show()) return;
        List<int> pages;
        try { pages = PageRange.Parse(f.Str("range"), d.PageCount); } catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        PageTools.AddPageNumbers(d, pages, new PageNumberOptions { Format = f.Str("fmt"), Position = Enum.Parse<StampPosition>(f.Str("pos")), StartAt = (int)f.Num("start", 1), FontSize = (float)f.Num("size", 10), SkipFirstPage = f.Bool("skip") });
        _main.ShowToast("Page numbers added — Ctrl+Z to undo");
    }

    private async Task SplitAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Split PDF", $"{d.DisplayName} · {d.PageCount} pages", "Split");
        f.Radio("mode", "Split", new (string, string, string?)[]
        {
            ("every", "Every N pages", null), ("ranges", "By page ranges", "Separate files with semicolons: 1-3; 4-10; 11-"), ("size", "By maximum file size", null),
        }, "every");
        f.Number("n", "N pages", 1, 1, 100000);
        f.TextField("ranges", "Ranges", "1-" + Math.Max(1, d.PageCount / 2) + "; " + (d.PageCount / 2 + 1) + "-");
        f.Number("mb", "Maximum size (MB)", 10, 1, 10000);
        if (!f.Show()) return;
        var folder = await AppServices.Dialogs.PickFolderAsync(W, "Choose where to save the parts", DefaultFolder());
        if (folder == null) return;
        string mode = f.Str("mode"); int n = (int)f.Num("n", 1); string ranges = f.Str("ranges"); long max = (long)(f.Num("mb", 10) * 1048576);
        Run("Split " + d.DisplayName, "split", async t =>
        {
            var files = await Task.Run(() => PageTools.Split(d, folder, mode == "ranges" ? PageTools.SplitMode.Ranges : mode == "size" ? PageTools.SplitMode.MaxFileSize : PageTools.SplitMode.EveryNPages,
                n, ranges, max, new Progress<ExportProgress>(p => t.Report((double)p.Done / p.Total, p.CurrentFile ?? "")), t.Token));
            t.Status = $"{files.Count} files created";
            await Done(t, files.Take(5).ToArray());
            await AppServices.Finder.NotifyExportedAsync(files);
        });
    }

    private async Task ExtractPagesAsync()
    {
        var d = Doc!.Document;
        var range = Ui.Prompt("Extract Pages", $"Pages to extract (1–{d.PageCount}), e.g. 1-3, 7", PageRange.Format(new[] { View!.View.CurrentPage }));
        if (range == null) return;
        List<int> pages;
        try { pages = PageRange.Parse(range, d.PageCount); } catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        var outPath = await SaveTarget("Save extracted pages", $"{d.DisplayName} - pages {PageRange.Format(pages)}.pdf", FileFilter.Pdf);
        if (outPath == null) return;
        await Task.Run(() => d.ExtractPages(pages, outPath));
        await AppServices.Finder.NotifyExportedAsync(new[] { outPath });
        _main.ShowToast("Pages extracted");
    }

    private void PageResize()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Page Resize", "Scales page content to a new paper size (proportions kept).", "Resize");
        f.Choice("size", "Paper size", new[] { "A4", "Letter", "A3", "A5", "Legal", "Custom (mm)" }, "A4");
        f.Number("w", "Custom width (mm)", 210, 20, 5000);
        f.Number("h", "Custom height (mm)", 297, 20, 5000);
        f.Choice("orient", "Orientation", new[] { "Keep each page's orientation", "Portrait", "Landscape" }, "Keep each page's orientation");
        f.TextField("range", "Pages", "", "Empty = all pages");
        if (!f.Show()) return;
        var (w, h) = f.Str("size") == "Custom (mm)" ? ((float)(f.Num("w") / 25.4 * 72), (float)(f.Num("h") / 25.4 * 72)) : PaperSizes.Points(Enum.Parse<PaperSize>(f.Str("size")));
        List<int> pages;
        try { pages = PageRange.Parse(f.Str("range"), d.PageCount); } catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        foreach (var p in pages)
        {
            var info = d.GetPage(p);
            bool land = f.Str("orient") == "Landscape" || f.Str("orient").StartsWith("Keep") && info.Width > info.Height;
            float pw = land ? Math.Max(w, h) : Math.Min(w, h), ph = land ? Math.Min(w, h) : Math.Max(w, h);
            d.ResizePages(new[] { p }, pw, ph);
        }
        _main.ShowToast($"Resized {pages.Count} page(s)");
    }

    // ------------------------------------------------------------------ toolbox

    private void BlankPdf()
    {
        var f = new FormDialog("Blank PDF", null, "Create");
        f.Choice("size", "Paper size", new[] { "A4", "Letter", "A3", "A5", "Legal" }, "A4");
        f.Choice("orient", "Orientation", new[] { "Portrait", "Landscape" }, "Portrait");
        f.Number("pages", "Pages", 1, 1, 1000);
        if (!f.Show()) return;
        var (w, h) = PaperSizes.Points(Enum.Parse<PaperSize>(f.Str("size")));
        if (f.Str("orient") == "Landscape") (w, h) = (h, w);
        var doc = PageTools.CreateBlank((int)f.Num("pages", 1), w, h);
        doc.DisplayName = "Untitled";
        doc.MarkDirty();
        _main.AddDocument(doc);
    }

    private async Task PasswordAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Set Password", "Encrypts with AES-256 and writes a new file.", "Protect");
        f.PasswordField("open", "Password to open", "Leave empty to allow opening without a password (permissions only).");
        f.PasswordField("confirm", "Confirm password");
        f.PasswordField("owner", "Permissions password (optional)", "Needed to change permissions. A random one is used if empty.");
        f.Check("print", "Allow printing", true);
        f.Check("copy", "Allow copying text and images", true);
        f.Check("edit", "Allow editing", false);
        f.Check("annot", "Allow comments and form filling", true);
        f.Validate = x => x.Str("open") != x.Str("confirm") ? "The passwords don't match." : x.Str("open").Length == 0 && x.Str("owner").Length == 0 ? "Enter a password to open, or a permissions password." : null;
        if (!f.Show()) return;
        var outPath = await SaveTarget("Save protected PDF", d.DisplayName + " (protected).pdf", FileFilter.Pdf);
        if (outPath == null) return;
        var opts = new PasswordOptions { OpenPassword = f.Str("open"), OwnerPassword = f.Str("owner"), AllowPrinting = f.Bool("print"), AllowCopying = f.Bool("copy"), AllowEditing = f.Bool("edit"), AllowAnnotations = f.Bool("annot"), AllowFormFilling = f.Bool("annot") };
        Run("Protect " + d.DisplayName, "password", async t =>
        {
            var src = await Task.Run(() => SourcePath(d));
            await Task.Run(() => PdfSecurity.SetPassword(src, outPath, opts, d.Password));
            await Done(t, outPath);
        });
    }

    private async Task WatermarkAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Watermark", "Added as real content on each page (undoable).", "Add");
        f.Radio("kind", "Type", new (string, string, string?)[] { ("text", "Text", null), ("image", "Image", null) }, "text");
        f.TextField("text", "Text", "CONFIDENTIAL");
        string? imagePath = null;
        f.FilePicker("image", "Image", "", async () => { var p = await AppServices.Dialogs.OpenAsync(f.Window, "Watermark image", false, FileFilter.Images); return p.FirstOrDefault(); });
        f.Number("size", "Font size", 60, 8, 300);
        f.Number("opacity", "Opacity (%)", 15, 2, 100);
        f.Number("angle", "Rotation (degrees)", 45, -180, 180);
        f.Check("behind", "Place behind page content", false);
        f.TextField("range", "Pages", "", "Empty = all pages");
        if (!f.Show()) return;
        imagePath = f.Str("image");
        List<int> pages;
        try { pages = PageRange.Parse(f.Str("range"), d.PageCount); } catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        var o = new WatermarkOptions
        {
            Text = f.Str("kind") == "text" ? f.Str("text") : null, Image = f.Str("kind") == "image" && File.Exists(imagePath) ? await File.ReadAllBytesAsync(imagePath) : null,
            FontSize = (float)f.Num("size", 60), Opacity = (float)f.Num("opacity", 15) / 100, RotationDegrees = (float)f.Num("angle", 45), BehindContent = f.Bool("behind"),
        };
        PageTools.AddWatermark(d, pages, o);
        _main.ShowToast("Watermark added — Ctrl+Z to undo");
    }

    private async Task MetadataAsync()
    {
        var d = Doc!.Document;
        var m = await Task.Run(() => PdfSecurity.ReadMetadata(d));
        var f = new FormDialog("Document Properties", $"{d.DisplayName} · {d.PageCount} pages · PDF {d.FileVersion / 10.0:0.0}{(d.IsEncrypted ? " · encrypted" : "")}{(d.SignatureCount > 0 ? $" · {d.SignatureCount} signature(s)" : "")}", "Save");
        f.TextField("title", "Title", m.Title ?? "");
        f.TextField("author", "Author", m.Author ?? "");
        f.TextField("subject", "Subject", m.Subject ?? "");
        f.TextField("keywords", "Keywords", m.Keywords ?? "");
        f.Note($"Created: {m.Created?.ToString() ?? "—"}    Modified: {m.Modified?.ToString() ?? "—"}\nCreator: {m.Creator ?? "—"}    Producer: {m.Producer ?? "—"}");
        if (!f.Show()) return;
        if (d.FilePath == null) { Ui.Info("Save first", "Save the document before editing its properties."); return; }
        if (d.IsDirty && !Ui.Confirm("Save changes first?", "Metadata is written to the file on disk. Your other unsaved changes will be saved too.", "Save")) return;
        if (d.IsDirty) await View!.SaveAsync();
        var path = d.FilePath!;
        // The open document reads from this file, so write to a temp file, then reopen.
        var tmp = path + ".meta.tmp";
        var meta = new PdfMetadata { Title = f.Str("title"), Author = f.Str("author"), Subject = f.Str("subject"), Keywords = f.Str("keywords") };
        var pw = d.Password;
        await Task.Run(() => PdfSecurity.WriteMetadata(path, tmp, meta, pw));
        int page = View!.View.CurrentPage;
        await _main.CloseTabAsync(Doc!);
        File.Move(tmp, path, true);
        await _main.OpenFilesAsync(new[] { path }, page);
        _main.ShowToast("Properties saved");
    }

    // ------------------------------------------------------------------ convert

    private async Task ImagesToPdfAsync()
    {
        var files = await AppServices.Dialogs.OpenAsync(W, "Choose images", true, FileFilter.Images);
        if (files.Length == 0) return;
        var f = new FormDialog("Images to PDF", $"{files.Length} image(s). JPEGs are embedded without re-compression.", "Create");
        f.Choice("paper", "Page size", Enum.GetNames<PaperSize>(), nameof(PaperSize.FitImage));
        f.Choice("orient", "Orientation", Enum.GetNames<ImagePageOrientation>(), nameof(ImagePageOrientation.Auto));
        f.Number("margin", "Margin (mm)", 0, 0, 100);
        if (!f.Show()) return;
        var outPath = await AppServices.Dialogs.SaveAsync(W, "Save PDF", System.IO.Path.GetFileNameWithoutExtension(files[0]) + ".pdf", System.IO.Path.GetDirectoryName(files[0]), FileFilter.Pdf);
        if (outPath == null) return;
        var opts = new ImagesToPdfOptions { Paper = Enum.Parse<PaperSize>(f.Str("paper")), Orientation = Enum.Parse<ImagePageOrientation>(f.Str("orient")), MarginPt = (float)(f.Num("margin") / 25.4 * 72) };
        Run("Images to PDF", "convert", async t =>
        {
            await Task.Run(() => ImagesToPdf.Convert(files, outPath, opts, new Progress<double>(p => t.Report(p, "Adding images")), t.Token));
            await Done(t, outPath);
        });
    }

    private async Task OfficeToPdfAsync(string title, FileFilter filter)
    {
        var files = await AppServices.Dialogs.OpenAsync(W, title, true, filter);
        if (files.Length == 0) return;
        var folder = files.Length == 1 ? null : await AppServices.Dialogs.PickFolderAsync(W, "Save PDFs to", System.IO.Path.GetDirectoryName(files[0]));
        string? single = files.Length == 1 ? await AppServices.Dialogs.SaveAsync(W, "Save PDF", System.IO.Path.GetFileNameWithoutExtension(files[0]) + ".pdf", System.IO.Path.GetDirectoryName(files[0]), FileFilter.Pdf) : null;
        if (single == null && folder == null) return;
        Run(title, "convert", async t =>
        {
            var outs = new List<string>();
            for (int i = 0; i < files.Length; i++)
            {
                t.Report(i / (double)files.Length, "Converting " + System.IO.Path.GetFileName(files[i]));
                var target = single ?? System.IO.Path.Combine(folder!, System.IO.Path.GetFileNameWithoutExtension(files[i]) + ".pdf");
                await PdfConverter.OfficeToPdfAsync(files[i], target, t.Token);
                outs.Add(target);
            }
            await Done(t, outs.ToArray());
        });
    }

    /// <summary>Non-PDF files opened/dropped: convert to a new untitled PDF tab.</summary>
    public async Task ConvertAndOpenAsync(string[] files)
    {
        var images = files.Where(f => IsImage(System.IO.Path.GetExtension(f).ToLowerInvariant())).ToArray();
        var others = files.Except(images).ToArray();
        if (images.Length > 0)
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-" + Guid.NewGuid().ToString("N") + ".pdf");
            await Task.Run(() => ImagesToPdf.Convert(images, tmp, new ImagesToPdfOptions()));
            var bytes = await File.ReadAllBytesAsync(tmp);
            var d = PdfDocument.OpenBytes(bytes, null, System.IO.Path.GetFileNameWithoutExtension(images[0]));
            d.MarkDirty();
            _main.AddDocument(d);
        }
        foreach (var f in others)
        {
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pdfstudio-" + Guid.NewGuid().ToString("N") + ".pdf");
            try
            {
                _main.ShowToast("Converting " + System.IO.Path.GetFileName(f) + "…");
                await PdfConverter.OfficeToPdfAsync(f, tmp);
                var d = PdfDocument.OpenBytes(await File.ReadAllBytesAsync(tmp), null, System.IO.Path.GetFileNameWithoutExtension(f));
                d.MarkDirty();
                _main.AddDocument(d);
            }
            catch (Exception ex) { Ui.Message("Can't open " + System.IO.Path.GetFileName(f), ex.Message); }
        }
    }

    private async Task PdfToImagesAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("PDF to Images", "Renders each page as an image.", "Export");
        f.Choice("format", "Format", new[] { "PNG", "JPEG", "TIFF", "WebP" }, "PNG");
        f.Choice("dpi", "Resolution", new[] { "72 dpi", "150 dpi", "300 dpi", "600 dpi", "Custom" }, "150 dpi");
        f.Number("custom", "Custom dpi", 200, 20, 1200);
        f.Choice("pages", "Pages", new[] { "All pages", "Current page", "Selected / range" }, "All pages");
        f.TextField("range", "Range", "", "e.g. 1-5, 8");
        f.Number("quality", "JPEG/WebP quality", 90, 10, 100);
        f.Check("gray", "Greyscale", false);
        f.Check("zip", "Save as a single ZIP file", false);
        if (!f.Show()) return;
        int dpi = f.Str("dpi") == "Custom" ? (int)f.Num("custom", 200) : int.Parse(f.Str("dpi").Split(' ')[0]);
        List<int> pages;
        try { pages = f.Str("pages") switch { "Current page" => new List<int> { View!.View.CurrentPage }, "Selected / range" => PageRange.Parse(f.Str("range"), d.PageCount), _ => Enumerable.Range(0, d.PageCount).ToList() }; }
        catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        var fmt = Enum.Parse<PageImageFormat>(f.Str("format") == "JPEG" ? "Jpeg" : f.Str("format") == "WebP" ? "WebP" : f.Str("format") == "TIFF" ? "Tiff" : "Png");
        bool zip = f.Bool("zip");
        string? dest = zip ? await SaveTarget("Save ZIP", d.DisplayName + " images.zip", FileFilter.Zip) : await AppServices.Dialogs.PickFolderAsync(W, "Choose a folder for the images", DefaultFolder());
        if (dest == null) return;
        var o = new PageExportOptions { Format = fmt, Dpi = dpi, JpegQuality = (int)f.Num("quality", 90), Grayscale = f.Bool("gray"), Zip = zip };
        Run($"Export {pages.Count} page images", "images", async t =>
        {
            var outs = await Task.Run(() => PageImageExporter.Export(d, pages, dest, o, new Progress<ExportProgress>(p => t.Report((double)p.Done / p.Total, $"Page {p.Done} of {p.Total}")), t.Token));
            await Done(t, zip ? new[] { dest } : outs.Take(1).ToArray());
            if (!zip) await AppServices.Finder.NotifyExportedAsync(outs);
        });
    }

    private async Task PdfToWordAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("PDF to Word", "Creates an editable .docx. Scanned pages are recognised with offline OCR.", "Convert");
        f.Radio("mode", "Layout", new (string, string, string?)[]
        {
            ("flow", "Editable Document", "Natural paragraphs, headings, lists and tables that reflow in Word."),
            ("layout", "Preserve Layout", "Each page keeps its size; text boxes sit where they are on the page."),
        }, S.WordPreserveLayoutDefault ? "layout" : "flow");
        f.Check("images", "Include images", true);
        f.Check("ocr", "Recognise scanned pages (OCR)", true);
        if (!f.Show()) return;
        var target = await SaveTarget("Save Word document", d.DisplayName + ".docx", FileFilter.Word);
        if (target == null) return;
        var o = new WordConversionOptions { Mode = f.Str("mode") == "layout" ? WordLayoutMode.PreserveLayout : WordLayoutMode.EditableFlow, IncludeImages = f.Bool("images"), OcrScannedPages = f.Bool("ocr"), OcrLanguage = S.OcrLanguage };
        var engine = o.OcrScannedPages ? AppServices.Ocr : null;
        Run("PDF to Word — " + d.DisplayName, "convert", async t =>
        {
            await PdfConverter.ToWordAsync(d, Enumerable.Range(0, d.PageCount).ToList(), target, o, engine, new Progress<ConversionProgress>(p => t.Report((double)p.Page / p.PageCount, $"{p.Stage} {p.Page} of {p.PageCount}")), t.Token);
            await Done(t, target);
        });
    }

    private async Task ConvertAsync(string title, string ext, FileFilter filter)
    {
        var d = Doc!.Document;
        var target = await SaveTarget("Save " + filter.Name, $"{d.DisplayName}.{ext}", filter);
        if (target == null) return;
        var engine = AppServices.Ocr;
        Run($"{title} — {d.DisplayName}", "convert", async t =>
        {
            var pages = Enumerable.Range(0, d.PageCount).ToList();
            var prog = new Progress<ConversionProgress>(p => t.Report((double)p.Page / p.PageCount, $"{p.Stage} {p.Page} of {p.PageCount}"));
            switch (ext)
            {
                case "txt": await PdfConverter.ToTextAsync(d, pages, target, engine, S.OcrLanguage, prog, t.Token); break;
                case "xlsx": await PdfConverter.ToExcelAsync(d, pages, target, engine, prog, t.Token); break;
                case "pptx": await PdfConverter.ToPowerPointAsync(d, pages, target, engine, prog, t.Token); break;
            }
            await Done(t, target);
        });
    }

    // ------------------------------------------------------------------ AI

    /// <summary>True when AI can be used; otherwise explains how to enable it.</summary>
    public static bool EnsureAi(Window owner)
    {
        if (S.AiEnabled && AppServices.HasApiKey) return true;
        if (Ui.Message("Set up Ask Copilot", "AI features use your own OpenAI API key (billed by OpenAI, separately from ChatGPT). Nothing is sent until you start an AI action, and you'll see what will be sent first.\n\nEverything else in PDF Studio works offline without AI.", "Open AI settings", "Not now") == 0)
            new SettingsWindow("ai") { Owner = owner }.ShowDialog();
        return S.AiEnabled && AppServices.HasApiKey;
    }

    private void OpenCopilot(string? action)
    {
        if (Doc == null || !EnsureAi(W)) return;
        View!.OpenCopilot(action);
    }

    private async Task TranslateAsync()
    {
        if (!EnsureAi(W)) return;
        var d = Doc!.Document;
        var f = new FormDialog("Translate Document", "Each page is translated with structure (headings, lists, tables) preserved.", "Continue");
        f.TextField("target", "Translate into", S.TranslationTargetLanguage);
        f.TextField("source", "From (leave empty to detect)", "");
        f.Choice("pages", "Pages", new[] { "All pages", "Current page", "Range" }, "All pages");
        f.TextField("range", "Range", "");
        f.Radio("output", "Output", new (string, string, string?)[] { ("docx", "Editable Word document", null), ("pdf", "Translated PDF", "Created from the translated Word document (needs Microsoft Office or LibreOffice).") }, "docx");
        f.Check("sideBySide", "When it's a PDF, open the original and the translation side by side", true);
        if (!f.Show()) return;
        bool sideBySide = f.Bool("sideBySide");
        S.TranslationTargetLanguage = f.Str("target"); S.Save();
        List<int> pages;
        try { pages = f.Str("pages") switch { "Current page" => new List<int> { View!.View.CurrentPage }, "Range" => PageRange.Parse(f.Str("range"), d.PageCount), _ => Enumerable.Range(0, d.PageCount).ToList() }; }
        catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        var index = await Doc!.GetIndexAsync();
        var copilot = AppServices.CreateCopilot();
        long chars = pages.Sum(p => (long)index.PageTexts[p].Length);
        long tokens = ModelCatalog.EstimateTokens(new string(' ', (int)Math.Min(int.MaxValue, chars)));
        var cost = ModelCatalog.EstimateCost(ModelCatalog.Find(AppServices.Models, copilot.Model), tokens + pages.Count * 300, (long)(tokens * 1.2));
        if (!ConfirmUpload($"{pages.Count} page(s) of text (≈{tokens:N0} tokens)", cost, index.PagesWithoutText.Intersect(pages).Count())) return;
        bool pdf = f.Str("output") == "pdf";
        var target = await SaveTarget("Save translation", $"{d.DisplayName} ({f.Str("target")}).{(pdf ? "pdf" : "docx")}", pdf ? FileFilter.Pdf : FileFilter.Word);
        if (target == null) return;
        string to = f.Str("target"), from = f.Str("source");
        Run($"Translate {d.DisplayName} → {to}", "ai", async t =>
        {
            var res = await copilot.TranslateAsync(index, pages, to, from, new Progress<(int done, int total)>(p => t.Report((double)p.done / p.total, $"Translating page {p.done} of {p.total}")), t.Token);
            var md = string.Join("\n\n", res.OrderBy(r => r.Key).Select(r => r.Value));
            var model = MarkdownToDoc.Convert(md, $"{d.DisplayName} ({to})");
            var docx = pdf ? System.IO.Path.ChangeExtension(target, ".docx") : target;
            DocxWriter.Write(model, docx);
            if (pdf) { await PdfConverter.OfficeToPdfAsync(docx, target, t.Token); try { File.Delete(docx); } catch { } }
            t.Status = "Done — machine translation: have important documents reviewed by a person.";
            await Done(t, target);
            if (pdf && sideBySide)
                await Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    var translated = await _main.OpenWithPasswordAsync(target);
                    if (translated != null && !d.IsDisposed) CompareWindow.Show(W, d, translated, ownsA: false, diff: false);
                });
        });
    }

    private async Task TranscribeAsync()
    {
        var d = Doc!.Document;
        var f = new FormDialog("Transcribe Document", "Extracts the written content of pages.", "Continue");
        f.Radio("method", "Method", new (string, string, string?)[]
        {
            ("ocr", "Transcribe with OCR (offline)", "Runs on this PC. Free."),
            ("ai", "Transcribe with AI", "Sends page images to OpenAI. Better for handwriting and complex layouts."),
        }, S.DefaultTranscription == TranscriptionMethod.Ai ? "ai" : "ocr");
        f.Choice("pages", "Pages", new[] { "Current page", "All pages", "Range" }, "Current page");
        f.TextField("range", "Range", "");
        f.Radio("output", "Output", new (string, string, string?)[] { ("docx", "Word document", null), ("txt", "Text file", null), ("pdf", "Searchable PDF (adds an OCR text layer)", "Uses offline OCR for exact positions.") }, "docx");
        if (!f.Show()) return;
        List<int> pages;
        try { pages = f.Str("pages") switch { "Current page" => new List<int> { View!.View.CurrentPage }, "Range" => PageRange.Parse(f.Str("range"), d.PageCount), _ => Enumerable.Range(0, d.PageCount).ToList() }; }
        catch (FormatException ex) { Ui.Info("Pages", ex.Message); return; }
        string output = f.Str("output");
        if (f.Str("method") == "ocr" || output == "pdf") { await OcrAsync(); return; }
        if (!EnsureAi(W)) return;
        var copilot = AppServices.CreateCopilot(S.VisionModel ?? S.DefaultModel);
        var plan = copilot.PlanTranscription(pages.Count);
        if (!ConfirmUpload($"{pages.Count} page image(s)", plan.EstimatedUsd, 0)) return;
        var target = await SaveTarget("Save transcription", d.DisplayName + " transcription." + output, output == "txt" ? FileFilter.Text : FileFilter.Word);
        if (target == null) return;
        Run("AI transcription — " + d.DisplayName, "ai", async t =>
        {
            var res = await copilot.TranscribeAsync(d, pages, new Progress<(int done, int total)>(p => t.Report((double)p.done / p.total, $"Page {p.done} of {p.total}")), t.Token);
            var md = string.Join("\n\n", res.OrderBy(r => r.Key).Select(r => r.Value));
            if (output == "txt") await File.WriteAllTextAsync(target, MarkdownToDoc.Convert(md).ToPlainText(), t.Token);
            else DocxWriter.Write(MarkdownToDoc.Convert(md, d.DisplayName), target);
            await Done(t, target);
        });
    }

    private async Task PresentationAsync()
    {
        if (!EnsureAi(W)) return;
        var index = await Doc!.GetIndexAsync();
        PresentationWizard.Show(W, Doc!, index);
    }

    private async Task AiCompareAsync()
    {
        if (!EnsureAi(W)) return;
        var a = Doc;
        var fb = await AppServices.Dialogs.OpenAsync(W, a == null ? "Choose two PDFs" : "Choose the PDF to compare with", a == null, FileFilter.Pdf);
        if (fb.Length == 0 || a == null && fb.Length < 2) return;
        var docA = a?.Document ?? await _main.OpenWithPasswordAsync(fb[0]);
        var docB = await _main.OpenWithPasswordAsync(fb[^1]);
        if (docA == null || docB == null) return;
        var ia = a != null ? await a.GetIndexAsync() : await Task.Run(() => DocumentIndex.Build(docA));
        var ib = await Task.Run(() => DocumentIndex.Build(docB));
        if (!ConfirmUpload("text of both documents", null, 0)) return;
        var copilot = AppServices.CreateCopilot();
        var target = await SaveTarget("Save comparison report", $"Comparison - {docA.DisplayName} vs {docB.DisplayName}.docx", FileFilter.Word);
        if (target == null) return;
        Run("AI comparison", "ai", async t =>
        {
            t.Report(double.NaN, "Comparing…");
            var r = await copilot.CompareAsync(ia, docA.DisplayName, ib, docB.DisplayName, null, t.Token);
            DocxWriter.Write(MarkdownToDoc.Convert($"# Comparison\n\n_{r.Basis}_\n\n" + r.Text, "Comparison"), target);
            await Done(t, target);
            if (a == null) docA.Dispose();
            docB.Dispose();
        });
    }

    /// <summary>The privacy/cost confirmation shown before anything is sent to OpenAI.</summary>
    public static bool ConfirmUpload(string what, double? usd, int pagesWithoutText)
    {
        var cost = usd.HasValue ? $"Estimated cost: about ${usd.Value:0.00} (an estimate — OpenAI bills actual usage)." : "Cost can't be estimated for this model.";
        var warn = pagesWithoutText > 0 ? $"\n\n{pagesWithoutText} page(s) have no text layer and won't be included. Run Recognise Text first, or use AI transcription." : "";
        if (!S.ConfirmBeforeUpload && (usd ?? 0) < (S.ConfirmAboveUsd ?? double.MaxValue)) return true;
        return Ui.Confirm("Send to OpenAI?", $"This will send {what} from this document to OpenAI using your API key.\n\n{cost}\n\nDon't send pupils' or other people's personal information unless you're permitted to.{warn}", "Send");
    }
}
