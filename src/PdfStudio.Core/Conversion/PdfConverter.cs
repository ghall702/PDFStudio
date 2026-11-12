using System.Diagnostics;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Tools;

namespace PdfStudio.Core.Conversion;

public sealed record ConversionProgress(int Page, int PageCount, string Stage);

public sealed record OfficeConversionOptions
{
    /// <summary>1-based slide numbers to keep (PowerPoint).</summary>
    public IReadOnlyList<int>? Slides { get; init; }
    /// <summary>Worksheets to convert (Excel); null/empty = whole workbook.</summary>
    public IReadOnlyList<string>? Sheets { get; init; }
    /// <summary>Force orientation (Excel); null = keep the workbook's page setup.</summary>
    public bool? Landscape { get; init; }
    public bool FitToPageWidth { get; init; }
    public bool IgnorePrintAreas { get; init; }
}

public sealed class OfficeConversionResult
{
    public string Engine { get; set; } = "";
    public List<string> Warnings { get; } = new();
}

public sealed record WordConversionOptions
{
    public WordLayoutMode Mode { get; init; } = WordLayoutMode.EditableFlow;
    /// <summary>OCR pages without a text layer (scans). Requires an OCR engine.</summary>
    public bool OcrScannedPages { get; init; } = true;
    public string OcrLanguage { get; init; } = "en";
    public bool IncludeImages { get; init; } = true;
    /// <summary>Scanned pages: in preserve-layout mode the page image can sit behind the editable text.</summary>
    public bool ScanBackgroundImage { get; init; }
}

/// <summary>Converts PDFs to Word/Text/Excel/PowerPoint and Office documents to PDF.</summary>
public static class PdfConverter
{
    // ------------------------------------------------------------------ PDF → DocModel

    public static async Task<DocModel> ToDocModelAsync(PdfDocument doc, IReadOnlyList<int> pages, WordConversionOptions o,
        IOcrEngine? ocr = null, IReadOnlyDictionary<int, OcrPageResult>? ocrResults = null,
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var model = new DocModel { Title = doc.DisplayName };
        for (int k = 0; k < pages.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pages[k];
            var info = doc.GetPage(p);
            progress?.Report(new ConversionProgress(k + 1, pages.Count, "Reading page"));
            List<LayoutWord> words;
            bool scanned = false;
            if (ocrResults != null && ocrResults.TryGetValue(p, out var given)) { words = LayoutAnalyzer.WordsFromOcr(given); scanned = true; }
            else
            {
                words = LayoutAnalyzer.WordsFromTextLayer(doc, p);
                if (words.Count < 5 && o.OcrScannedPages && ocr != null)
                {
                    progress?.Report(new ConversionProgress(k + 1, pages.Count, "Recognising text (OCR)"));
                    var r = await PageOcr.RecognizePageAsync(doc, p, ocr, o.OcrLanguage, true, PageOcr.DefaultDpi, ct).ConfigureAwait(false);
                    words = LayoutAnalyzer.WordsFromOcr(r);
                    scanned = true;
                }
            }
            PageGraphics? graphics = null;
            if (!scanned) { try { graphics = LayoutAnalyzer.GraphicsFromPage(doc, p); } catch { } }
            var sec = LayoutAnalyzer.Analyze(words, info.Width, info.Height, o.Mode, 0, graphics);
            if (o.IncludeImages && !scanned) InsertImages(doc, p, sec, o.Mode);
            if (scanned && o.ScanBackgroundImage && o.Mode == WordLayoutMode.PreserveLayout)
            {
                var png = PageImageExporter.RenderEncoded(doc, p, new PageExportOptions { Dpi = 150, Format = PageImageFormat.Jpeg, JpegQuality = 80 }, ct);
                sec.Blocks.Insert(0, new ImageBlock { Data = png, ContentType = "image/jpeg", Position = new Placement(0, 0, info.Width, info.Height), WidthPt = info.Width, AltText = $"Scan of page {p + 1}" });
            }
            foreach (var b in sec.Blocks) b.SourcePage = p + 1;
            if (o.Mode == WordLayoutMode.EditableFlow && model.Sections.Count > 0)
            {
                // Flow: keep one section; separate pages only by content flow (like Word's own PDF import).
                model.Sections[0].Blocks.AddRange(sec.Blocks);
            }
            else model.Sections.Add(sec);
        }
        if (model.Sections.Count == 0) model.Sections.Add(new DocSection());
        return model;
    }

    private static void InsertImages(PdfDocument doc, int p, DocSection sec, WordLayoutMode mode)
    {
        var info = doc.GetPage(p);
        List<PageImage> images;
        try { images = ImageEditor.GetImages(doc, p); } catch { return; }
        foreach (var img in images.Where(i => i.Bounds.Width > 24 && i.Bounds.Height > 24))
        {
            byte[] data; string ext;
            try { (data, ext) = ImageEditor.Export(doc, p, img); } catch { continue; }
            if (ext == ".jp2") continue; // Word can't display JPEG 2000
            var place = new Placement(img.Bounds.Left, info.Height - img.Bounds.Top, img.Bounds.Width, img.Bounds.Height);
            var block = new ImageBlock { Data = data, ContentType = ext == ".jpg" ? "image/jpeg" : "image/png", PixelWidth = img.PixelWidth, PixelHeight = img.PixelHeight, WidthPt = img.Bounds.Width, Position = place, SourcePage = p + 1 };
            if (mode == WordLayoutMode.PreserveLayout) { sec.Blocks.Insert(0, block); continue; }
            // Flow: insert before the first block that starts below the image's top.
            int at = sec.Blocks.FindIndex(b => b.Position != null && b.Position.Y >= place.Y - 2);
            if (at < 0) sec.Blocks.Add(block); else sec.Blocks.Insert(at, block);
        }
    }

    public static async Task ToWordAsync(PdfDocument doc, IReadOnlyList<int> pages, string outputPath, WordConversionOptions o, IOcrEngine? ocr = null,
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var model = await ToDocModelAsync(doc, pages, o, ocr, null, progress, ct).ConfigureAwait(false);
        progress?.Report(new ConversionProgress(pages.Count, pages.Count, "Writing Word document"));
        DocxWriter.Write(model, outputPath, o.Mode);
    }

    public static async Task ToTextAsync(PdfDocument doc, IReadOnlyList<int> pages, string outputPath, IOcrEngine? ocr = null, string lang = "en",
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        for (int k = 0; k < pages.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new ConversionProgress(k + 1, pages.Count, "Extracting text"));
            var text = doc.GetPageText(pages[k]);
            if (text.Trim().Length < 10 && ocr != null)
                text = (await PageOcr.RecognizePageAsync(doc, pages[k], ocr, lang, true, PageOcr.DefaultDpi, ct).ConfigureAwait(false)).Text;
            sb.Append(text.TrimEnd()).Append("\n\f\n");
        }
        await File.WriteAllTextAsync(outputPath, sb.ToString(), new UTF8Encoding(true), ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ PDF → Excel

    /// <summary>Every detected table becomes a worksheet; pages without tables get their lines as rows.</summary>
    public static async Task ToExcelAsync(PdfDocument doc, IReadOnlyList<int> pages, string outputPath, IOcrEngine? ocr = null,
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var model = await ToDocModelAsync(doc, pages, new WordConversionOptions { Mode = WordLayoutMode.PreserveLayout, IncludeImages = false }, ocr, null, progress, ct).ConfigureAwait(false);
        var sheets = new List<(string name, List<List<string>> rows)>();
        foreach (var sec in model.Sections)
        {
            int page = sec.Blocks.FirstOrDefault()?.SourcePage ?? sheets.Count + 1;
            var tables = sec.Blocks.OfType<TableBlock>().ToList();
            if (tables.Count > 0)
                for (int t = 0; t < tables.Count; t++) sheets.Add(($"Page {page}" + (tables.Count > 1 ? $" table {t + 1}" : ""), tables[t].Rows));
            else
            {
                var rows = sec.Blocks.OfType<ParagraphBlock>().Select(pb => SplitColumns(pb.Text)).Where(r => r.Count > 0).ToList();
                if (rows.Count > 0) sheets.Add(($"Page {page}", rows));
            }
        }
        if (sheets.Count == 0) sheets.Add(("Sheet1", new List<List<string>>()));
        WriteXlsx(outputPath, sheets);
    }

    private static List<string> SplitColumns(string s) => s.Split(new[] { "  ", "\t" }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();

    public static void WriteXlsx(string path, IReadOnlyList<(string name, List<List<string>> rows)> sheets)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        WriteXlsx(fs, sheets);
    }

    public static void WriteXlsx(Stream stream, IReadOnlyList<(string name, List<List<string>> rows)> sheets)
    {
        using var doc = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook);
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var sheetsEl = wb.Workbook.AppendChild(new Sheets());
        var stylesPart = wb.AddNewPart<WorkbookStylesPart>();
        stylesPart.Stylesheet = new Stylesheet(
            new Fonts(new Font(), new Font(new Bold())),
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
            new Borders(new Border()),
            new CellFormats(new CellFormat(), new CellFormat { FontId = 1, ApplyFont = true }));
        uint id = 1;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, rows) in sheets)
        {
            var ws = wb.AddNewPart<WorksheetPart>();
            var data = new SheetData();
            uint r = 1;
            foreach (var row in rows)
            {
                var xr = new Row { RowIndex = r };
                for (int c = 0; c < row.Count; c++)
                {
                    var v = row[c];
                    var cell = new Cell { CellReference = ColName(c) + r };
                    if (double.TryParse(v.Replace(",", "").Replace("£", "").Replace("$", "").Replace("€", "").Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num) && v.Any(char.IsDigit) && !v.Contains('/'))
                    { cell.DataType = CellValues.Number; cell.CellValue = new CellValue(num); }
                    else { cell.DataType = CellValues.InlineString; cell.InlineString = new InlineString(new Text(v)); }
                    if (r == 1) cell.StyleIndex = 1;
                    xr.Append(cell);
                }
                data.Append(xr);
                r++;
            }
            ws.Worksheet = new Worksheet(data);
            var nm = new string(name.Where(ch => !"[]:*?/\\".Contains(ch)).ToArray());
            nm = nm.Length > 31 ? nm[..31] : nm;
            for (int k = 2; !usedNames.Add(nm); k++) nm = (nm.Length > 27 ? nm[..27] : nm) + " " + k;
            sheetsEl.Append(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = id++, Name = nm });
        }
        wb.Workbook.Save();
    }

    private static string ColName(int c) { var s = ""; c++; while (c > 0) { int m = (c - 1) % 26; s = (char)('A' + m) + s; c = (c - 1) / 26; } return s; }

    // ------------------------------------------------------------------ PDF → PowerPoint (non-AI)

    /// <summary>One slide per page, same proportions, editable text boxes at their positions plus the page's images.</summary>
    public static async Task ToPowerPointAsync(PdfDocument doc, IReadOnlyList<int> pages, string outputPath, IOcrEngine? ocr = null,
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var model = await ToDocModelAsync(doc, pages, new WordConversionOptions { Mode = WordLayoutMode.PreserveLayout }, ocr, null, progress, ct).ConfigureAwait(false);
        Presentation.PptxPageWriter.Write(model, outputPath);
    }

    // ------------------------------------------------------------------ Office → PDF

    public static string? FindLibreOffice()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                if (!string.IsNullOrEmpty(pf)) candidates.Add(Path.Combine(pf, "LibreOffice", "program", "soffice.exe"));
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (dir.Length > 0) candidates.Add(Path.Combine(dir, OperatingSystem.IsWindows() ? "soffice.exe" : "soffice"));
        candidates.Add("/usr/bin/soffice");
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Converts .doc/.docx/.xls/.xlsx/.ppt/.pptx/.odt/.rtf/.txt… to PDF. Uses Microsoft Office when installed
    /// (exact fidelity), otherwise LibreOffice. Throws with guidance when neither exists.
    /// </summary>
    public static async Task OfficeToPdfAsync(string inputPath, string outputPath, CancellationToken ct = default)
        => await OfficeToPdfAsync(inputPath, outputPath, new OfficeConversionOptions(), ct).ConfigureAwait(false);

    /// <summary>
    /// Office → PDF with options: selected slides (any engine: the deck is converted, then exactly those pages are kept),
    /// selected worksheets, orientation, fit-to-width and print areas (Microsoft Excel; LibreOffice converts whole workbooks).
    /// </summary>
    public static async Task<OfficeConversionResult> OfficeToPdfAsync(string inputPath, string outputPath, OfficeConversionOptions o, CancellationToken ct = default)
    {
        var result = new OfficeConversionResult();
        var ext = Path.GetExtension(inputPath).ToLowerInvariant();
        bool excel = ext is ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".csv";
        bool needsSelection = o.Slides is { Count: > 0 };
        var target = needsSelection ? outputPath + ".all.pdf" : outputPath;
        try
        {
            bool done = false;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    done = excel && (o.Sheets is { Count: > 0 } || o.Landscape != null || o.FitToPageWidth || o.IgnorePrintAreas)
                        ? await OfficeAutomation.TryConvertExcelAsync(inputPath, target, o, ct).ConfigureAwait(false)
                        : await OfficeAutomation.TryConvertAsync(inputPath, target, ct).ConfigureAwait(false);
                    if (done) result.Engine = "Microsoft Office";
                }
                catch (Exception ex) { result.Warnings.Add("Microsoft Office couldn't convert the file (" + ex.Message + "); trying LibreOffice."); }
            }
            if (!done)
            {
                await OfficeToPdfCoreAsync(inputPath, target, ct).ConfigureAwait(false);
                result.Engine = "LibreOffice";
                if (excel && o.Sheets is { Count: > 0 }) result.Warnings.Add("LibreOffice converts the whole workbook; worksheet selection needs Microsoft Excel.");
                if (excel && (o.Landscape != null || o.FitToPageWidth)) result.Warnings.Add("Orientation and fit-to-width were taken from the workbook's own page setup (LibreOffice).");
            }
            if (needsSelection)
            {
                using var all = Documents.PdfDocument.Open(target);
                var keep = o.Slides!.Select(s => s - 1).Where(i => i >= 0 && i < all.PageCount).Distinct().OrderBy(i => i).ToList();
                if (keep.Count == 0) throw new InvalidOperationException("None of the selected slides exist in the presentation.");
                all.ExtractPages(keep, outputPath);
            }
        }
        finally { if (needsSelection && File.Exists(target)) try { File.Delete(target); } catch { } }
        return result;
    }

    /// <summary>Worksheet names of an .xlsx/.xlsm workbook (empty for formats that can't be read without Office).</summary>
    public static IReadOnlyList<string> WorksheetNames(string path)
    {
        try
        {
            using var doc = SpreadsheetDocument.Open(path, false);
            return doc.WorkbookPart?.Workbook.Sheets?.Elements<Sheet>().Select(s => s.Name?.Value ?? "").Where(n => n.Length > 0).ToList() ?? new List<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>Slide count of a .pptx (0 if unreadable).</summary>
    public static int SlideCount(string path)
    {
        try { using var p = PresentationDocument.Open(path, false); return p.PresentationPart?.SlideParts.Count() ?? 0; }
        catch { return 0; }
    }

    private static async Task OfficeToPdfCoreAsync(string inputPath, string outputPath, CancellationToken ct)
    {
        Exception? officeError = null;
        var soffice = FindLibreOffice();
        if (soffice == null)
            throw new InvalidOperationException(officeError != null
                ? "Microsoft Office could not convert the file: " + officeError.Message
                : "Converting Office documents needs Microsoft Office or the free LibreOffice to be installed.");
        var outDir = Path.Combine(Path.GetTempPath(), "pdfstudio-convert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        try
        {
            var profile = new Uri(Path.Combine(outDir, "profile")).AbsoluteUri;
            var psi = new ProcessStartInfo(soffice) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-env:UserInstallation=" + profile, "--headless", "--norestore", "--convert-to", "pdf", "--outdir", outDir, inputPath }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            var produced = Path.Combine(outDir, Path.GetFileNameWithoutExtension(inputPath) + ".pdf");
            if (!File.Exists(produced)) throw new InvalidOperationException("LibreOffice did not produce a PDF: " + await p.StandardError.ReadToEndAsync(ct));
            File.Copy(produced, outputPath, true);
        }
        finally { try { Directory.Delete(outDir, true); } catch { } }
    }
}

/// <summary>Late-bound Microsoft Office automation (no interop assemblies; nothing loads unless Office is used).</summary>
internal static class OfficeAutomation
{
    /// <summary>Excel with page-setup options and worksheet selection (each chosen sheet exported, then merged in order).</summary>
    public static Task<bool> TryConvertExcelAsync(string input, string output, OfficeConversionOptions o, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult(false);
        var type = Type.GetTypeFromProgID("Excel.Application");
        if (type == null) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>();
        var t = new Thread(() =>
        {
            dynamic? app = null;
            var parts = new List<string>();
            try
            {
                app = Activator.CreateInstance(type)!;
                app.Visible = false; app.DisplayAlerts = false;
                var wb = app.Workbooks.Open(input, 0, true);
                var names = new List<string>();
                foreach (var ws in wb.Worksheets) names.Add((string)ws.Name);
                var chosen = o.Sheets is { Count: > 0 } ? names.Where(n => o.Sheets.Contains(n)).ToList() : names;
                foreach (var name in chosen)
                {
                    if (ct.IsCancellationRequested) break;
                    var ws = wb.Worksheets[name];
                    if (o.Landscape != null) ws.PageSetup.Orientation = o.Landscape.Value ? 2 : 1; // xlLandscape / xlPortrait
                    if (o.FitToPageWidth) { ws.PageSetup.Zoom = false; ws.PageSetup.FitToPagesWide = 1; ws.PageSetup.FitToPagesTall = false; }
                    var part = Path.Combine(Path.GetTempPath(), "pdfstudio-xl-" + Guid.NewGuid().ToString("N") + ".pdf");
                    ws.ExportAsFixedFormat(0, part, 0, true, o.IgnorePrintAreas); // xlTypePDF, standard quality
                    if (File.Exists(part)) parts.Add(part);
                }
                wb.Close(false);
                if (parts.Count == 0) { tcs.TrySetResult(false); return; }
                Tools.PageTools.Merge(parts, output);
                tcs.TrySetResult(File.Exists(output));
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
            finally
            {
                foreach (var p in parts) try { File.Delete(p); } catch { }
                try { app?.Quit(); } catch { }
                if (app != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(app);
            }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    public static Task<bool> TryConvertAsync(string input, string output, CancellationToken ct)
    {
        var ext = Path.GetExtension(input).ToLowerInvariant();
        string? progId = ext switch
        {
            ".doc" or ".docx" or ".rtf" or ".odt" or ".txt" or ".docm" => "Word.Application",
            ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".csv" => "Excel.Application",
            ".ppt" or ".pptx" or ".pptm" or ".odp" => "PowerPoint.Application",
            _ => null,
        };
        if (progId == null || !OperatingSystem.IsWindows()) return Task.FromResult(false);
        var type = Type.GetTypeFromProgID(progId);
        if (type == null) return Task.FromResult(false);
        var tcs = new TaskCompletionSource<bool>();
        // Office automation needs an STA thread.
        var t = new Thread(() =>
        {
            dynamic? app = null;
            try
            {
                app = Activator.CreateInstance(type)!;
                switch (progId)
                {
                    case "Word.Application":
                        app.Visible = false; app.DisplayAlerts = 0;
                        var d = app.Documents.Open(input, false, true, false);
                        d.ExportAsFixedFormat(output, 17); // wdExportFormatPDF
                        d.Close(false);
                        break;
                    case "Excel.Application":
                        app.Visible = false; app.DisplayAlerts = false;
                        var wb = app.Workbooks.Open(input, 0, true);
                        wb.ExportAsFixedFormat(0, output); // xlTypePDF
                        wb.Close(false);
                        break;
                    case "PowerPoint.Application":
                        var pres = app.Presentations.Open(input, -1, 0, 0); // ReadOnly, Untitled=false, WithWindow=false
                        pres.SaveAs(output, 32); // ppSaveAsPDF
                        pres.Close();
                        break;
                }
                tcs.TrySetResult(File.Exists(output));
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
            finally
            {
                try { app?.Quit(); } catch { }
                if (app != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(app);
            }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }
}
