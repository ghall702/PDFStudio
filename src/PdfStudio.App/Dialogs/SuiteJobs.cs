using System.Text;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Tools;
using PdfStudio.Services;

namespace PdfStudio.Dialogs;

/// <summary>
/// Definitions of the file-based i ♡ tools. Each is a thin adapter over an existing engine service (merge, split,
/// compression, OCR, conversion, PDF/A, repair, security…) — no tool has its own processing engine.
/// </summary>
public static class SuiteJobs
{
    private static readonly string[] PositionNames = { "Bottom centre", "Bottom right", "Bottom left", "Top centre", "Top right", "Top left", "Centre" };
    private static StampPosition Pos(string s) => s switch
    {
        "Bottom right" => StampPosition.BottomRight, "Bottom left" => StampPosition.BottomLeft, "Top centre" => StampPosition.TopCenter,
        "Top right" => StampPosition.TopRight, "Top left" => StampPosition.TopLeft, "Centre" => StampPosition.Center, _ => StampPosition.BottomCenter,
    };
    private static (byte, byte, byte) Rgb(string hex)
    {
        try { var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex); return (c.R, c.G, c.B); }
        catch { return (60, 60, 60); }
    }

    private static PdfDocument Open(JobFile f) => PdfDocument.Open(f.Path, f.Password);
    private static List<int> Pages(string spec, int count)
    {
        spec = spec.Trim();
        if (spec.Length == 0 || spec.StartsWith("all", StringComparison.OrdinalIgnoreCase)) return Enumerable.Range(0, count).ToList();
        return PageRange.Parse(System.Text.RegularExpressions.Regex.Replace(spec, @"\blast\b", count.ToString(), System.Text.RegularExpressions.RegexOptions.IgnoreCase), count);
    }

    private static byte[] RenderFirstPagePng(PdfDocument d)
    {
        var info = d.GetPage(0);
        using var buf = d.RenderPage(0, 560 / Math.Max(info.Width, info.Height), Core.Documents.RenderOptions.Display, GatePriority.Background)
                       ?? throw new InvalidOperationException("Couldn't render the page.");
        return PageImageExporter.Encode(buf, PageImageFormat.Png, 90, 96, false);
    }

    private static IOcrEngine? Ocr => AppServices.Ocr;

    private static void EachFile(JobRun r, int i, string what) => r.Report(i / (double)Math.Max(1, r.Files.Count), $"{what} {r.Files[i].Name} ({i + 1} of {r.Files.Count})");

    public static SuiteJob Get(string id) => id switch
    {
        // ---------------------------------------------------------------- Organise
        "merge" => new SuiteJob
        {
            Id = id, Multiple = true, Ordered = true, PerFileRanges = true, ProcessLabel = "Merge PDF",
            Options = (o, files) =>
            {
                o.Text("name", "File name", files.Count > 0 ? Path.GetFileNameWithoutExtension(files[0].Path) + " (merged)" : "Merged");
                o.Note("Drag files to change the order. Leave “Pages” empty to include a whole file.");
            },
            Estimate = r => Task.FromResult<string?>(r.Files.Count < 2 ? "Add at least two PDFs." : $"{r.Files.Sum(f => f.Pages)} pages in total from {r.Files.Count} files."),
            Run = r =>
            {
                if (r.Files.Count < 2) throw new InvalidOperationException("Add at least two PDFs to merge.");
                var output = r.Out(OutputNames.Safe(r.O.Str("name").Trim().Length > 0 ? r.O.Str("name") : "Merged"), "", ".pdf");
                PageTools.Merge(r.Files.Select(f => new MergeInput(f.Path, f.Range, f.Password)).ToList(), output, new Progress<ExportProgress>(p => r.Report((double)p.Done / p.Total, "Adding " + p.CurrentFile)), r.Token);
                var o = new JobOutcome(); o.Outputs.Add(output);
                using (var d = PdfDocument.Open(output)) o.Summary = $"Merged {r.Files.Count} files into {d.PageCount} pages.";
                return Task.FromResult(o);
            },
        },
        "split" => new SuiteJob
        {
            Id = id, ProcessLabel = "Split PDF",
            Options = (o, files) =>
            {
                o.Radio("mode", "Split", new (string, string, string?)[]
                {
                    ("ranges", "By page ranges", "Each range becomes its own PDF, e.g. 1-3; 4-10; 11-"),
                    ("extract", "Extract pages", "The listed pages go into one new PDF, e.g. 2, 5-7"),
                    ("each", "Every page", "One PDF per page"),
                    ("groups", "Groups of pages", "A new PDF every N pages"),
                }, "ranges");
                o.Text("ranges", "Pages", files.FirstOrDefault()?.Pages is int n && n > 1 ? $"1-{Math.Max(1, n / 2)}; {n / 2 + 1}-{n}" : "1");
                o.Number("every", "Pages per file", 2, 1, Math.Max(2, files.FirstOrDefault()?.Pages ?? 100));
                o.Check("zip", "Put the files in a ZIP", false);
            },
            Run = r =>
            {
                var f = r.Files[0];
                using var d = Open(f);
                d.DisplayName = Path.GetFileNameWithoutExtension(f.Path);
                var mode = r.O.Str("mode");
                var (m, n, ranges) = mode switch
                {
                    "extract" => (PageTools.SplitMode.ExtractToOneFile, 1, r.O.Str("ranges")),
                    "each" => (PageTools.SplitMode.EveryNPages, 1, (string?)null),
                    "groups" => (PageTools.SplitMode.EveryNPages, (int)r.O.Num("every", 2), (string?)null),
                    _ => (PageTools.SplitMode.Ranges, 1, r.O.Str("ranges")),
                };
                var outs = PageTools.Split(d, r.OutputFolder, m, Math.Max(1, n), ranges, 0, new Progress<ExportProgress>(p => r.Report((double)p.Done / p.Total, p.CurrentFile ?? "")), r.Token).ToList();
                if (outs.Count == 0) throw new InvalidOperationException("No pages matched those ranges.");
                var o = new JobOutcome();
                if (r.O.Bool("zip") && outs.Count > 1) o.Outputs.Add(OutputPackaging.Zip(outs, r.Out(f.Path, " (split)", ".zip"), deleteSources: true));
                else o.Outputs.AddRange(outs);
                o.Summary = $"Created {outs.Count} PDF{(outs.Count == 1 ? "" : "s")}.";
                return Task.FromResult(o);
            },
        },
        "rotate" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Rotate",
            Options = (o, files) =>
            {
                o.Radio("angle", "Rotation", new (string, string, string?)[] { ("1", "90° clockwise", null), ("2", "180°", null), ("3", "270° (90° anticlockwise)", null) }, "1");
                o.Text("pages", "Pages", "all", "“all”, or e.g. 1, 3-5, last");
            },
            Preview = r => Task.Run(() =>
            {
                using var d = Open(r.Files[0]);
                if (Pages(r.O.Str("pages"), d.PageCount).Contains(0)) d.RotatePages(new[] { 0 }, int.Parse(r.O.Str("angle") is { Length: > 0 } a ? a : "1"));
                return (byte[]?)RenderFirstPagePng(d);
            }),
            Run = r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    EachFile(r, i, "Rotating");
                    using var d = Open(r.Files[i]);
                    d.RotatePages(Pages(r.O.Str("pages"), d.PageCount), int.Parse(r.O.Str("angle")));
                    var output = r.Out(r.Files[i].Path, " (rotated)", ".pdf");
                    d.Save(output, new SaveOptions { BecomeDocumentPath = false });
                    o.Outputs.Add(output);
                }
                return Task.FromResult(o);
            },
        },
        "page-numbers" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Add page numbers",
            Options = (o, files) =>
            {
                o.Choice("format", "Format", new[] { "{n}", "Page {n}", "Page {n} of {N}", "{n} / {N}", "- {n} -" }, "{n}", "{n} = page number, {N} = total");
                o.Choice("style", "Numbering", new[] { "1, 2, 3", "i, ii, iii", "I, II, III", "a, b, c", "A, B, C" }, "1, 2, 3");
                o.Choice("position", "Position", PositionNames.Take(6), "Bottom centre");
                o.Number("start", "Start at", 1, 1, 9999);
                o.Choice("font", "Font", new[] { "Helvetica", "Times-Roman", "Courier", "Arial", "Georgia", "Segoe UI" }, "Helvetica");
                o.Number("size", "Size (pt)", 10, 6, 36);
                o.Color("color", "Colour", "#3C3C3C");
                o.Text("exclude", "Don't number these pages", "", "e.g. 1 (a cover page)");
                o.Check("countExcluded", "Excluded pages still count", true);
                o.Number("margin", "Distance from edge (pt)", 28, 8, 120);
            },
            Preview = r => Task.Run(() =>
            {
                using var d = Open(r.Files[0]);
                var opt = NumberOptions(r, d.PageCount);
                PageTools.AddPageNumbers(d, new[] { 0 }, opt with { Format = opt.Format.Replace("{N}", PageTools.FormatNumber(Total(opt, d.PageCount), opt.Style)) });
                return (byte[]?)RenderFirstPagePng(d);
            }),
            Run = r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    EachFile(r, i, "Numbering");
                    using var d = Open(r.Files[i]);
                    PageTools.AddPageNumbers(d, Enumerable.Range(0, d.PageCount).ToList(), NumberOptions(r, d.PageCount));
                    var output = r.Out(r.Files[i].Path, " (numbered)", ".pdf");
                    d.Save(output, new SaveOptions { BecomeDocumentPath = false });
                    o.Outputs.Add(output);
                }
                return Task.FromResult(o);
            },
        },

        // ---------------------------------------------------------------- Optimise
        "compress" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Compress PDF",
            Options = (o, files) =>
            {
                o.Radio("preset", "Compression", new (string, string, string?)[]
                {
                    ("Extreme", "Extreme compression", "Smallest file; images at 96 dpi, lower quality."),
                    ("Recommended", "Recommended compression", "Good quality, much smaller (150 dpi)."),
                    ("Low", "Low compression", "Highest quality, less reduction (220 dpi)."),
                    ("Custom", "Advanced custom", "Choose resolution and quality yourself."),
                }, "Recommended");
                o.Number("dpi", "Maximum image resolution (dpi)", 150, 50, 600, 10);
                o.Number("quality", "JPEG quality", 72, 20, 95);
                o.Check("gray", "Convert images to greyscale", false);
                o.Check("meta", "Remove metadata", false);
                o.Note("Processing stays on this PC. Text and vector graphics are kept exactly.");
            },
            Estimate = r => Task.Run(() =>
            {
                var sb = new StringBuilder();
                var s = Settings(r);
                foreach (var f in r.Files.Take(3))
                {
                    r.Token.ThrowIfCancellationRequested();
                    var e = PdfCompressor.Estimate(f.Path, new[] { s }, f.Password, null, r.Token)[0];
                    sb.AppendLine($"{f.Name}: {ToolHost.FormatSize(e.OriginalBytes)} → about {ToolHost.FormatSize(e.EstimatedBytes)} (−{e.ReductionPercent:0}%)");
                }
                if (r.Files.Count > 3) sb.AppendLine($"…and {r.Files.Count - 3} more file(s).");
                return (string?)sb.ToString().TrimEnd();
            }),
            Run = r =>
            {
                var o = new JobOutcome();
                var sb = new StringBuilder();
                long before = 0, after = 0;
                var s = Settings(r);
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i];
                    var output = r.Out(f.Path, " (compressed)", ".pdf");
                    int n = i;
                    var res = PdfCompressor.Compress(f.Path, output, s, f.Password, new Progress<CompressionProgress>(p => r.Report((n + (double)p.Page / Math.Max(1, p.PageCount)) / r.Files.Count, $"{f.Name}: {p.Stage}")), r.Token);
                    o.Outputs.Add(output);
                    before += res.OriginalBytes; after += res.OutputBytes;
                    sb.AppendLine($"{f.Name}: {ToolHost.FormatSize(res.OriginalBytes)} → {ToolHost.FormatSize(res.OutputBytes)} (−{res.ReductionPercent:0}%), {res.ImagesRecompressed} image(s) recompressed" + (res.SignaturesInvalidated > 0 ? $", {res.SignaturesInvalidated} signature(s) no longer valid" : ""));
                }
                if (r.Files.Count > 1) sb.AppendLine($"Total: {ToolHost.FormatSize(before)} → {ToolHost.FormatSize(after)} (−{(before == 0 ? 0 : 100.0 * (before - after) / before):0}%)");
                o.Summary = sb.ToString().TrimEnd();
                return Task.FromResult(o);
            },
        },
        "repair" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Repair PDF",
            Options = (o, _) => o.Note("The damaged file is never changed: the repaired copy is saved as a new file, with a report of what was recovered."),
            Run = r =>
            {
                var o = new JobOutcome(); var sb = new StringBuilder();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i];
                    var output = r.Out(f.Path, " (repaired)", ".pdf");
                    var rep = PdfRepair.Repair(f.Path, output, f.Password, new Progress<string>(s => r.Report(i / (double)r.Files.Count, $"{f.Name}: {s}")), r.Token);
                    if (rep.OutputPath != null) o.Outputs.Add(rep.OutputPath);
                    sb.AppendLine($"— {f.Name} —").AppendLine(rep.ToText());
                }
                o.Summary = sb.ToString().TrimEnd();
                return Task.FromResult(o);
            },
        },
        "pdfa" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Convert to PDF/A",
            Options = (o, _) =>
            {
                o.Radio("level", "Conformance", new (string, string, string?)[]
                {
                    ("A2b", PdfALevel.A2b.Label(), "Visual appearance preserved. Best for most documents."),
                    ("A2u", PdfALevel.A2u.Label(), "Also guarantees text can be extracted as Unicode."),
                    ("A3b", PdfALevel.A3b.Label(), "Like 2b, and allows attached source files."),
                    ("A1b", PdfALevel.A1b.Label(), "For systems that require PDF/A-1 (no transparency)."),
                }, "A2b");
                o.Note(PdfAValidator.FindVeraPdf() is { } v || AppServices.Settings.VeraPdfPath is { Length: > 0 }
                    ? "veraPDF was found and will validate every result."
                    : "Results are checked by PDF Studio. For certified ISO validation install the free veraPDF validator; until then files are not called compliant.");
            },
            Run = r =>
            {
                var o = new JobOutcome(); var sb = new StringBuilder();
                var level = Enum.Parse<PdfALevel>(r.O.Str("level") is { Length: > 0 } l ? l : "A2b");
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i];
                    EachFile(r, i, "Converting");
                    var output = r.Out(f.Path, " (PDF-A)", ".pdf");
                    var res = PdfAConverter.Convert(f.Path, output, level, f.Password, AppServices.Settings.VeraPdfPath, r.Token);
                    o.Outputs.Add(output);
                    sb.AppendLine($"— {f.Name} —").AppendLine(res.Validation.Verdict);
                    foreach (var fix in res.Fixes) sb.AppendLine("✓ " + fix);
                    foreach (var issue in res.Validation.Issues.Where(x => x.Severity == PdfAIssueSeverity.Error)) sb.AppendLine($"✕ {issue.Message} (rule {issue.Rule})");
                    sb.AppendLine();
                }
                o.Summary = sb.ToString().TrimEnd();
                return Task.FromResult(o);
            },
        },

        // ---------------------------------------------------------------- Convert
        "pdf-to-word" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Convert to Word",
            Options = (o, _) =>
            {
                o.Radio("mode", "Layout", new (string, string, string?)[]
                {
                    ("flow", "Editable Document", "Real paragraphs, headings, lists and tables that reflow naturally."),
                    ("layout", "Preserve Layout", "Text and images placed where they are on the page (still editable)."),
                }, AppServices.Settings.WordPreserveLayoutDefault ? "layout" : "flow");
                o.Check("ocr", "Recognise text in scanned pages (OCR)", true, Ocr == null ? "No OCR engine is available on this PC." : $"Engine: {Ocr.Name}");
                o.Check("images", "Include images", true);
                o.Text("pages", "Pages", "all");
            },
            Run = async r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    var output = r.Out(f.Path, "", ".docx");
                    await PdfConverter.ToWordAsync(d, Pages(r.O.Str("pages"), d.PageCount), output, new WordConversionOptions
                    {
                        Mode = r.O.Str("mode") == "layout" ? WordLayoutMode.PreserveLayout : WordLayoutMode.EditableFlow,
                        OcrScannedPages = r.O.Bool("ocr"), IncludeImages = r.O.Bool("images"), OcrLanguage = AppServices.Settings.OcrLanguage,
                    }, r.O.Bool("ocr") ? Ocr : null, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: {p.Stage} {p.Page}/{p.PageCount}")), r.Token);
                    o.Outputs.Add(output);
                }
                return o;
            },
        },
        "pdf-to-ppt" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Convert to PowerPoint",
            Options = (o, _) =>
            {
                o.Radio("mode", "Slides", new (string, string, string?)[]
                {
                    ("editable", "Editable slides", "Text boxes and images rebuilt where they are on the page — you can edit everything."),
                    ("exact", "Exact page pictures", "Each slide shows the page exactly as a picture (not editable). Use for complex pages."),
                }, "editable");
                o.Check("ocr", "Recognise text in scanned pages (OCR)", true);
                o.Note("This converts existing pages. To design a new presentation from the content, use Ask Copilot ▸ Generate Presentation.");
            },
            Run = async r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    var output = r.Out(f.Path, "", ".pptx");
                    var pages = Enumerable.Range(0, d.PageCount).ToList();
                    if (r.O.Str("mode") == "exact")
                    {
                        var model = new DocModel { Title = d.DisplayName };
                        foreach (var p in pages)
                        {
                            r.Token.ThrowIfCancellationRequested();
                            r.Report((n + (double)p / pages.Count) / r.Files.Count, $"{f.Name}: page {p + 1}");
                            var info = d.GetPage(p);
                            var img = PageImageExporter.RenderEncoded(d, p, new PageExportOptions { Dpi = 150, Format = PageImageFormat.Jpeg, JpegQuality = 88 }, r.Token);
                            var sec = new DocSection { WidthPt = info.Width, HeightPt = info.Height };
                            sec.Blocks.Add(new ImageBlock { Data = img, ContentType = "image/jpeg", Position = new Placement(0, 0, info.Width, info.Height), WidthPt = info.Width, AltText = $"Page {p + 1}" });
                            model.Sections.Add(sec);
                        }
                        Core.Presentation.PptxPageWriter.Write(model, output);
                    }
                    else await PdfConverter.ToPowerPointAsync(d, pages, output, r.O.Bool("ocr") ? Ocr : null, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: {p.Stage}")), r.Token);
                    o.Outputs.Add(output);
                }
                return o;
            },
        },
        "pdf-to-excel" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Convert to Excel",
            Options = (o, _) =>
            {
                o.Check("ocr", "Recognise scanned tables (OCR)", true, Ocr == null ? "No OCR engine is available on this PC." : null);
                o.Text("pages", "Pages", "all");
                o.Note("Every detected table becomes a worksheet; row and column structure is kept.");
            },
            Run = async r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    var output = r.Out(f.Path, "", ".xlsx");
                    await PdfConverter.ToExcelAsync(d, Pages(r.O.Str("pages"), d.PageCount), output, r.O.Bool("ocr") ? Ocr : null, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: {p.Stage}")), r.Token);
                    o.Outputs.Add(output);
                }
                return o;
            },
        },
        "word-to-pdf" or "ppt-to-pdf" or "excel-to-pdf" => new SuiteJob
        {
            Id = id, Inputs = SuiteInput.Office, Multiple = true, ProcessLabel = "Convert to PDF",
            Options = (o, files) =>
            {
                if (id == "ppt-to-pdf")
                {
                    int slides = files.FirstOrDefault() is { } f && f.Path.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) ? PdfConverter.SlideCount(f.Path) : 0;
                    o.Text("slides", "Slides", "all", slides > 0 ? $"“all”, or e.g. 1-5, 8 ({slides} slides in the first file)" : "“all”, or e.g. 1-5, 8");
                }
                if (id == "excel-to-pdf")
                {
                    var sheets = files.FirstOrDefault() is { } f ? PdfConverter.WorksheetNames(f.Path) : Array.Empty<string>();
                    o.Text("sheets", "Worksheets", "", sheets.Count > 0 ? "Empty = whole workbook. Available: " + string.Join(", ", sheets) : "Empty = whole workbook, or names separated by commas.");
                    o.Choice("orientation", "Orientation", new[] { "As set in the workbook", "Portrait", "Landscape" }, "As set in the workbook");
                    o.Check("fit", "Fit each sheet to the page width", false);
                    o.Check("ignorePrintAreas", "Ignore print areas", false);
                }
                o.Note(OperatingSystem.IsWindows() && Type.GetTypeFromProgID(id switch { "word-to-pdf" => "Word.Application", "ppt-to-pdf" => "PowerPoint.Application", _ => "Excel.Application" }) != null
                    ? "Uses Microsoft Office on this PC for exact layout and fonts."
                    : PdfConverter.FindLibreOffice() != null ? "Uses LibreOffice on this PC." : "Needs Microsoft Office or the free LibreOffice to be installed.");
            },
            Run = async r =>
            {
                var o = new JobOutcome(); var notes = new HashSet<string>();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i];
                    EachFile(r, i, "Converting");
                    var output = r.Out(f.Path, "", ".pdf");
                    var opts = new OfficeConversionOptions();
                    if (id == "ppt-to-pdf" && r.O.Str("slides").Trim() is { Length: > 0 } s && !s.StartsWith("all", StringComparison.OrdinalIgnoreCase))
                        opts = opts with { Slides = PageRange.Parse(s, 10000).Select(x => x + 1).ToList() };
                    if (id == "excel-to-pdf")
                        opts = opts with
                        {
                            Sheets = r.O.Str("sheets").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() is { Count: > 0 } l ? l : null,
                            Landscape = r.O.Str("orientation") switch { "Portrait" => false, "Landscape" => true, _ => null },
                            FitToPageWidth = r.O.Bool("fit"), IgnorePrintAreas = r.O.Bool("ignorePrintAreas"),
                        };
                    var res = await PdfConverter.OfficeToPdfAsync(f.Path, output, opts, r.Token);
                    foreach (var w in res.Warnings) notes.Add(w);
                    notes.Add("Converted with " + res.Engine + ".");
                    o.Outputs.Add(output);
                }
                o.Summary = string.Join("\n", notes);
                return o;
            },
        },
        "pdf-to-jpg" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Export images",
            Options = (o, _) =>
            {
                o.Radio("mode", "What to export", new (string, string, string?)[]
                {
                    ("pages", "Convert pages to images", "Each page becomes a high-resolution image."),
                    ("embedded", "Extract embedded images", "The original photos and pictures inside the PDF, at their real resolution."),
                }, "pages");
                o.Choice("format", "Format", new[] { "JPEG", "PNG", "TIFF", "WebP" }, "JPEG");
                o.Number("dpi", "Resolution (dpi) — pages", 150, 72, 600, 6);
                o.Number("quality", "JPEG quality", 90, 40, 100);
                o.Text("pages", "Pages", "all");
                o.Check("zip", "Put the images in a ZIP", false);
            },
            Run = r =>
            {
                var o = new JobOutcome(); int total = 0;
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    d.DisplayName = Path.GetFileNameWithoutExtension(f.Path);
                    var pages = Pages(r.O.Str("pages"), d.PageCount);
                    bool zip = r.O.Bool("zip");
                    if (r.O.Str("mode") == "embedded")
                    {
                        var found = EmbeddedImageExtractor.Scan(d, pages, 32, 32, true, null, r.Token);
                        if (found.Count == 0) continue;
                        var dest = zip ? r.Out(f.Path, " images", ".zip") : r.OutputFolder;
                        var outs = EmbeddedImageExtractor.ExportAll(d, found, dest, zip, new Progress<ExportProgress>(p => r.Report((n + (double)p.Done / p.Total) / r.Files.Count, p.CurrentFile ?? "")), r.Token);
                        o.Outputs.AddRange(zip ? new[] { dest } : outs);
                        total += found.Count;
                    }
                    else
                    {
                        var fmt = r.O.Str("format") switch { "PNG" => PageImageFormat.Png, "TIFF" => PageImageFormat.Tiff, "WebP" => PageImageFormat.WebP, _ => PageImageFormat.Jpeg };
                        var dest = zip ? r.Out(f.Path, " pages", ".zip") : r.OutputFolder;
                        var outs = PageImageExporter.Export(d, pages, dest, new PageExportOptions { Format = fmt, Dpi = (int)r.O.Num("dpi", 150), JpegQuality = (int)r.O.Num("quality", 90), Zip = zip },
                            new Progress<ExportProgress>(p => r.Report((n + (double)p.Done / p.Total) / r.Files.Count, $"{f.Name}: page {p.Done} of {p.Total}")), r.Token);
                        o.Outputs.AddRange(outs);
                        total += pages.Count;
                    }
                }
                o.Summary = r.O.Str("mode") == "embedded" ? (total == 0 ? "No embedded images were found." : $"Extracted {total} original image(s).") : $"Exported {total} page image(s).";
                return Task.FromResult(o);
            },
        },
        "jpg-to-pdf" => new SuiteJob
        {
            Id = id, Inputs = SuiteInput.Image, Multiple = true, Ordered = true, ProcessLabel = "Convert to PDF",
            Options = (o, _) =>
            {
                o.Choice("paper", "Page size", new[] { "Fit to image", "A4", "Letter", "A3", "A5", "Legal" }, "A4");
                o.Choice("orientation", "Orientation", new[] { "Automatic", "Portrait", "Landscape" }, "Automatic");
                o.Choice("margin", "Margins", new[] { "None", "Small (12 pt)", "Medium (36 pt)", "Large (72 pt)" }, "Small (12 pt)");
                o.Radio("fit", "Placement", new (string, string, string?)[] { ("fit", "Fit", "The whole image is visible."), ("fill", "Fill", "The image covers the page; edges may be cropped.") }, "fit");
                o.Text("name", "File name", "Images");
                o.Note("JPEG photos are embedded without re-compression.");
            },
            Run = r =>
            {
                var output = r.Out(OutputNames.Safe(r.O.Str("name").Trim().Length > 0 ? r.O.Str("name") : "Images"), "", ".pdf");
                ImagesToPdf.Convert(r.Files.Select(f => f.Path).ToList(), output, new ImagesToPdfOptions
                {
                    Paper = r.O.Str("paper") switch { "Fit to image" => PaperSize.FitImage, "Letter" => PaperSize.Letter, "A3" => PaperSize.A3, "A5" => PaperSize.A5, "Legal" => PaperSize.Legal, _ => PaperSize.A4 },
                    Orientation = r.O.Str("orientation") switch { "Portrait" => ImagePageOrientation.Portrait, "Landscape" => ImagePageOrientation.Landscape, _ => ImagePageOrientation.Auto },
                    MarginPt = r.O.Str("margin") switch { "None" => 0, "Medium (36 pt)" => 36, "Large (72 pt)" => 72, _ => 12 },
                    Fill = r.O.Str("fit") == "fill",
                }, new Progress<double>(p => r.Report(p, "Adding images…")), r.Token);
                var o = new JobOutcome(); o.Outputs.Add(output); o.Summary = $"{r.Files.Count} image(s) → one PDF.";
                return Task.FromResult(o);
            },
        },
        "html-to-pdf" => new SuiteJob
        {
            Id = id, Inputs = SuiteInput.Html, AcceptsUrl = true, ProcessLabel = "Convert to PDF",
            Options = (o, _) =>
            {
                o.Choice("paper", "Paper size", new[] { "A4", "Letter", "Legal", "A3", "A5" }, "A4");
                o.Choice("orientation", "Orientation", new[] { "Portrait", "Landscape" }, "Portrait");
                o.Number("margin", "Margins (mm)", 12, 0, 40);
                o.Check("background", "Print background colours and images", true);
                o.Number("scale", "Scale (%)", 100, 30, 200, 5);
                o.Note(HtmlToPdf.FindBrowser() is { } b ? $"Rendered by {(b.Contains("msedge", StringComparison.OrdinalIgnoreCase) ? "Microsoft Edge" : Path.GetFileNameWithoutExtension(b))}, already installed — it runs only for the conversion." : "Needs Microsoft Edge (part of Windows) or Google Chrome.");
            },
            Run = async r =>
            {
                string source = r.Url is { Length: > 0 } u ? (HtmlToPdf.IsUrl(u) ? u : "https://" + u.TrimStart('/')) : r.Files.FirstOrDefault()?.Path ?? throw new InvalidOperationException("Enter a web address or add an HTML file.");
                var name = HtmlToPdf.IsUrl(source) ? new Uri(source).Host.Replace("www.", "") : Path.GetFileNameWithoutExtension(source);
                var output = r.Out(OutputNames.Safe(name), "", ".pdf");
                r.Report(0.2, "Loading the page…");
                await HtmlToPdf.ConvertAsync(source, output, new HtmlToPdfOptions
                {
                    Paper = Enum.Parse<HtmlPaper>(r.O.Str("paper") is { Length: > 0 } p ? p : "A4"), Landscape = r.O.Str("orientation") == "Landscape",
                    MarginMm = r.O.Num("margin", 12), PrintBackground = r.O.Bool("background"), Scale = r.O.Num("scale", 100) / 100,
                }, r.Token);
                var o = new JobOutcome(); o.Outputs.Add(output);
                using (var d = PdfDocument.Open(output)) o.Summary = $"{d.PageCount} page(s).";
                return o;
            },
        },
        "pdf-to-markdown" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Convert to Markdown",
            Options = (o, _) =>
            {
                o.Check("images", "Export embedded images (saved in a folder next to the .md)", false);
                o.Check("ocr", "Recognise text in scanned pages (OCR)", true);
                o.Check("pagebreaks", "Mark page breaks with comments", false);
                o.Text("pages", "Pages", "all");
            },
            Run = async r =>
            {
                var o = new JobOutcome();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    var output = r.Out(f.Path, "", ".md");
                    await MarkdownExport.ToMarkdownAsync(d, Pages(r.O.Str("pages"), d.PageCount), output, new MarkdownOptions
                    {
                        ExportImages = r.O.Bool("images"), OcrScannedPages = r.O.Bool("ocr"), OcrLanguage = AppServices.Settings.OcrLanguage, PageBreakComments = r.O.Bool("pagebreaks"),
                    }, r.O.Bool("ocr") ? Ocr : null, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: page {p.Page}")), r.Token);
                    o.Outputs.Add(output);
                }
                return o;
            },
        },

        // ---------------------------------------------------------------- Edit
        "watermark" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Add watermark",
            Options = (o, _) =>
            {
                o.Radio("kind", "Watermark", new (string, string, string?)[] { ("text", "Text", null), ("image", "Image", null) }, "text");
                o.Text("text", "Text", "CONFIDENTIAL");
                o.Choice("font", "Font", new[] { "Helvetica-Bold", "Helvetica", "Times-Bold", "Times-Roman", "Courier-Bold", "Arial", "Georgia" }, "Helvetica-Bold");
                o.Number("size", "Size (pt)", 60, 8, 200);
                o.Color("color", "Colour", "#C81E1E");
                o.File("image", "Image", FileFilter.Images);
                o.Number("scale", "Image width (% of page)", 50, 5, 100);
                o.Number("opacity", "Opacity (%)", 15, 2, 100);
                o.Number("rotation", "Rotation (°)", 45, -180, 180, 5);
                o.Choice("position", "Position", Enumerable.Reverse(PositionNames), "Centre");
                o.Check("behind", "Place behind the page content", false);
                o.Text("pages", "Pages", "all");
            },
            Preview = r => Task.Run(() =>
            {
                using var d = Open(r.Files[0]);
                PageTools.AddWatermark(d, new[] { 0 }, Watermark(r));
                return (byte[]?)RenderFirstPagePng(d);
            }),
            Run = r =>
            {
                var o = new JobOutcome();
                var wm = Watermark(r);
                for (int i = 0; i < r.Files.Count; i++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    EachFile(r, i, "Watermarking");
                    using var d = Open(r.Files[i]);
                    PageTools.AddWatermark(d, Pages(r.O.Str("pages"), d.PageCount), wm);
                    var output = r.Out(r.Files[i].Path, " (watermarked)", ".pdf");
                    d.Save(output, new SaveOptions { BecomeDocumentPath = false });
                    o.Outputs.Add(output);
                }
                return Task.FromResult(o);
            },
        },

        // ---------------------------------------------------------------- Security
        "unlock" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Unlock PDF",
            Options = (o, _) =>
            {
                o.Password("password", "Password", "The document's open password or owner (permissions) password.");
                o.Note("PDF Studio only removes protection when you supply the correct password. It never guesses or bypasses passwords.");
            },
            Run = r =>
            {
                var o = new JobOutcome(); var sb = new StringBuilder();
                for (int i = 0; i < r.Files.Count; i++)
                {
                    var f = r.Files[i];
                    if (!PdfSecurity.IsProtected(f.Path)) { sb.AppendLine($"{f.Name}: not protected — nothing to do."); continue; }
                    var output = r.Out(f.Path, " (unlocked)", ".pdf");
                    PdfSecurity.RemovePassword(f.Path, output, r.O.Str("password"));
                    o.Outputs.Add(output);
                    sb.AppendLine($"{f.Name}: protection removed.");
                }
                o.Summary = sb.ToString().TrimEnd();
                return Task.FromResult(o);
            },
        },
        "protect" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Protect PDF",
            Options = (o, _) =>
            {
                o.Password("open", "Password to open", "At least 6 characters recommended.");
                o.Password("confirm", "Repeat password");
                o.Password("owner", "Permissions password (optional)", "Needed to change the permissions below. Leave empty to generate one.");
                o.Check("print", "Allow printing", true);
                o.Check("copy", "Allow copying text and images", false);
                o.Check("edit", "Allow editing", false);
                o.Check("annotate", "Allow comments and form filling", true);
                o.Note("AES-256 encryption. A protected copy is saved as a new file — the original stays unprotected.");
            },
            Run = r =>
            {
                var pw = r.O.Str("open");
                if (pw.Length < 4) throw new InvalidOperationException("Choose a password of at least 4 characters.");
                if (pw != r.O.Str("confirm")) throw new InvalidOperationException("The passwords don't match.");
                var o = new JobOutcome();
                foreach (var f in r.Files)
                {
                    var output = r.Out(f.Path, " (protected)", ".pdf");
                    PdfSecurity.SetPassword(f.Path, output, new PasswordOptions
                    {
                        OpenPassword = pw, OwnerPassword = r.O.Str("owner") is { Length: > 0 } ow ? ow : null, AllowPrinting = r.O.Bool("print"),
                        AllowCopying = r.O.Bool("copy"), AllowEditing = r.O.Bool("edit"), AllowAnnotations = r.O.Bool("annotate"), AllowFormFilling = r.O.Bool("annotate"),
                    }, f.Password);
                    o.Outputs.Add(output);
                }
                o.Summary = "Keep the password safe: it can't be recovered if forgotten.";
                return Task.FromResult(o);
            },
        },

        // ---------------------------------------------------------------- Intelligence
        "ocr" => new SuiteJob
        {
            Id = id, Multiple = true, ProcessLabel = "Recognise text",
            Options = (o, _) =>
            {
                var engine = Ocr;
                if (engine == null) { o.Note("No offline OCR engine is available. Add a Windows language with “Optical character recognition” (Settings ▸ Time & language ▸ Language & region), or install Tesseract."); return; }
                o.Radio("output", "Result", new (string, string, string?)[]
                {
                    ("pdf", "Searchable PDF", "Invisible text over each scan: searchable and selectable; looks the same."),
                    ("word", "Editable Word document", "Paragraphs, headings, lists and tables."),
                    ("text", "Plain text", null),
                }, "pdf");
                o.Radio("wordmode", "Word layout", new (string, string, string?)[] { ("flow", "Editable Document", null), ("layout", "Preserve Layout", null) }, "flow");
                var langs = engine.Languages;
                o.Choice("lang", "Language", langs.Count > 0 ? langs : new[] { AppServices.Settings.OcrLanguage }, langs.FirstOrDefault(l => l.Equals(AppServices.Settings.OcrLanguage, StringComparison.OrdinalIgnoreCase)));
                o.Check("deskew", "Straighten skewed scans", AppServices.Settings.OcrDeskew);
                o.Check("onlyScans", "Only pages without text", true);
                o.Note($"Offline engine: {engine.Name}");
            },
            Run = async r =>
            {
                var engine = Ocr ?? throw new InvalidOperationException("No OCR engine is available on this PC.");
                var o = new JobOutcome();
                var lang = r.O.Str("lang") is { Length: > 0 } l ? l : AppServices.Settings.OcrLanguage;
                for (int i = 0; i < r.Files.Count; i++)
                {
                    var f = r.Files[i]; int n = i;
                    using var d = Open(f);
                    switch (r.O.Str("output"))
                    {
                        case "word":
                        {
                            var output = r.Out(f.Path, "", ".docx");
                            await PdfConverter.ToWordAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, new WordConversionOptions
                            {
                                Mode = r.O.Str("wordmode") == "layout" ? WordLayoutMode.PreserveLayout : WordLayoutMode.EditableFlow, OcrLanguage = lang,
                            }, engine, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: {p.Stage}")), r.Token);
                            o.Outputs.Add(output);
                            break;
                        }
                        case "text":
                        {
                            var output = r.Out(f.Path, "", ".txt");
                            await PdfConverter.ToTextAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, engine, lang, new Progress<ConversionProgress>(p => r.Report((n + (double)p.Page / p.PageCount) / r.Files.Count, $"{f.Name}: page {p.Page}")), r.Token);
                            o.Outputs.Add(output);
                            break;
                        }
                        default:
                        {
                            var pages = Enumerable.Range(0, d.PageCount).Where(p => !r.O.Bool("onlyScans") || !SearchableLayer.PageHasText(d, p)).ToList();
                            var results = new Dictionary<int, OcrPageResult>();
                            for (int k = 0; k < pages.Count; k++)
                            {
                                r.Token.ThrowIfCancellationRequested();
                                r.Report((n + (double)k / Math.Max(1, pages.Count)) / r.Files.Count, $"{f.Name}: recognising page {pages[k] + 1}");
                                results[pages[k]] = await PageOcr.RecognizePageAsync(d, pages[k], engine, lang, r.O.Bool("deskew"), AppServices.Settings.OcrDpi, r.Token);
                            }
                            if (results.Count > 0) SearchableLayer.Apply(d, results);
                            var output = r.Out(f.Path, " (searchable)", ".pdf");
                            d.Save(output, new SaveOptions { BecomeDocumentPath = false });
                            o.Outputs.Add(output);
                            o.Summary += $"{f.Name}: {results.Count} page(s) recognised, {results.Values.Sum(x => x.Words.Count)} words.\n";
                            break;
                        }
                    }
                }
                return o;
            },
        },
        _ => throw new ArgumentException("No tool window for " + id),
    };

    private static CompressionSettings Settings(JobRun r) => r.O.Str("preset") switch
    {
        "Extreme" => CompressionSettings.Extreme with { Grayscale = r.O.Bool("gray"), RemoveMetadata = true },
        "Low" => CompressionSettings.Low with { Grayscale = r.O.Bool("gray"), RemoveMetadata = r.O.Bool("meta") },
        "Custom" => new CompressionSettings { Level = CompressionPreset.Custom, MaxImageDpi = (int)r.O.Num("dpi", 150), JpegQuality = (int)r.O.Num("quality", 72), Grayscale = r.O.Bool("gray"), RemoveMetadata = r.O.Bool("meta") },
        _ => CompressionSettings.Recommended with { Grayscale = r.O.Bool("gray"), RemoveMetadata = r.O.Bool("meta") },
    };

    private static PageNumberOptions NumberOptions(JobRun r, int count) => new()
    {
        Format = r.O.Str("format") is { Length: > 0 } f ? f : "{n}", Position = Pos(r.O.Str("position")), StartAt = (int)r.O.Num("start", 1),
        Font = r.O.Str("font") is { Length: > 0 } fo ? fo : "Helvetica", FontSize = (float)r.O.Num("size", 10), Color = Rgb(r.O.Str("color")), MarginPt = (float)r.O.Num("margin", 28),
        Excluded = r.O.Str("exclude").Trim().Length > 0 ? Pages(r.O.Str("exclude"), count).ToHashSet() : new HashSet<int>(), CountExcludedPages = r.O.Bool("countExcluded"),
        Style = r.O.Str("style") switch { "i, ii, iii" => NumberStyle.RomanLower, "I, II, III" => NumberStyle.RomanUpper, "a, b, c" => NumberStyle.LetterLower, "A, B, C" => NumberStyle.LetterUpper, _ => NumberStyle.Arabic },
    };

    private static int Total(PageNumberOptions o, int count) => o.StartAt - 1 + (o.CountExcludedPages ? count : count - o.Excluded.Count);

    private static WatermarkOptions Watermark(JobRun r)
    {
        bool image = r.O.Str("kind") == "image";
        var imgPath = r.O.Str("image");
        if (image && !File.Exists(imgPath)) throw new InvalidOperationException("Choose an image for the watermark.");
        return new WatermarkOptions
        {
            Text = image ? null : r.O.Str("text"), Image = image ? File.ReadAllBytes(imgPath) : null, Font = r.O.Str("font") is { Length: > 0 } f ? f : "Helvetica-Bold",
            FontSize = (float)r.O.Num("size", 60), Color = Rgb(r.O.Str("color")), Opacity = (float)(r.O.Num("opacity", 15) / 100), RotationDegrees = (float)r.O.Num("rotation", 45),
            Position = Pos(r.O.Str("position")), BehindContent = r.O.Bool("behind"), ImageScale = (float)(r.O.Num("scale", 50) / 100),
        };
    }
}
