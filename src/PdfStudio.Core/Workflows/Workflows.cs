using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Tools;

namespace PdfStudio.Core.Workflows;

// ======================================================================== model

/// <summary>A saved, reusable sequence of tool steps.</summary>
public sealed class WorkflowDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New workflow";
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool BuiltIn { get; set; }
    public List<WorkflowStep> Steps { get; set; } = new();
    public DateTime Modified { get; set; } = DateTime.Now;

    public WorkflowDefinition Clone(string? newName = null)
    {
        var c = JsonSerializer.Deserialize<WorkflowDefinition>(JsonSerializer.Serialize(this))!;
        c.Id = Guid.NewGuid().ToString("N");
        c.BuiltIn = false;
        c.Name = newName ?? Name + " (copy)";
        c.Modified = DateTime.Now;
        return c;
    }
}

public sealed class WorkflowStep
{
    public string Type { get; set; } = "";
    public Dictionary<string, string> Options { get; set; } = new();
    public bool Enabled { get; set; } = true;

    public WorkflowStep() { }
    public WorkflowStep(string type, params (string key, string value)[] options)
    {
        Type = type;
        foreach (var (k, v) in options) Options[k] = v;
    }

    public string Get(string key, string def = "") => Options.TryGetValue(key, out var v) ? v : def;
    public int GetInt(string key, int def) => int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
    public double GetDouble(string key, double def) => double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
    public bool GetBool(string key, bool def) => Options.TryGetValue(key, out var v) ? v is "true" or "True" or "1" or "yes" : def;
}

public enum OptionKind { Text, Number, Choice, Bool, Pages, Password, Folder }

public sealed record StepOption(string Key, string Label, OptionKind Kind, string Default = "", IReadOnlyList<string>? Choices = null, string? Help = null);

public enum FileKind { Pdf, Image, Office, Html, Other }

/// <summary>What a step needs and produces, and how it runs.</summary>
public sealed class WorkflowStepType
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public string Glyph { get; init; } = "";
    public IReadOnlyList<StepOption> Options { get; init; } = Array.Empty<StepOption>();
    /// <summary>File kinds the step consumes; files of other kinds pass through untouched.</summary>
    public IReadOnlyList<FileKind> Accepts { get; init; } = new[] { FileKind.Pdf };
    /// <summary>Many inputs → one output (merge, images to PDF).</summary>
    public bool Combines { get; init; }
    public bool UsesAi { get; init; }
    public bool NeedsOcr { get; init; }
    /// <summary>Writes the results to their destination (Save step).</summary>
    public bool IsSave { get; init; }
    /// <summary>One input file → output files. Combining steps get all inputs at once through <see cref="RunAll"/>.</summary>
    public Func<StepRun, string, Task<IReadOnlyList<string>>>? RunOne { get; init; }
    public Func<StepRun, IReadOnlyList<string>, Task<IReadOnlyList<string>>>? RunAll { get; init; }

    public string Summarise(WorkflowStep s)
    {
        var parts = Options.Where(o => o.Kind != OptionKind.Password).Select(o => (o, v: s.Get(o.Key, o.Default))).Where(x => x.v.Length > 0 && x.o.Kind != OptionKind.Bool || x.o.Kind == OptionKind.Bool && x.v == "true")
            .Select(x => x.o.Kind == OptionKind.Bool ? x.o.Label : $"{x.o.Label}: {x.v}");
        return string.Join(" · ", parts);
    }
}

/// <summary>Everything a running step can use.</summary>
public sealed class StepRun
{
    public required WorkflowStep Step { get; init; }
    public required WorkflowContext Context { get; init; }
    public required string WorkDir { get; init; }
    public required int StepIndex { get; init; }
    public CancellationToken Token => Context.Token;
    public void Report(double fraction, string message) => Context.Progress?.Report(new WorkflowProgress(StepIndex, Context.StepCount, Step.Type, fraction, message));

    /// <summary>A fresh path in the work folder named after the original input (never collides).</summary>
    public string Out(string sourcePath, string suffix, string extension)
    {
        var name = Context.OriginalName(sourcePath) + suffix + extension;
        return PageImageExporter.UniquePath(Path.Combine(WorkDir, PageImageExporter.Sanitize(name)));
    }
}

public sealed record WorkflowProgress(int StepIndex, int StepCount, string StepType, double Fraction, string Message);

public sealed class WorkflowContext
{
    public IOcrEngine? Ocr { get; init; }
    public string OcrLanguage { get; init; } = "en";
    public IProgress<WorkflowProgress>? Progress { get; init; }
    public CancellationToken Token { get; init; }
    /// <summary>Where Save steps write when they don't name a folder (and where results go if there's no Save step).</summary>
    public string? DefaultOutputFolder { get; init; }
    /// <summary>Passwords for protected inputs (path → password).</summary>
    public IReadOnlyDictionary<string, string> Passwords { get; init; } = new Dictionary<string, string>();
    internal int StepCount { get; set; }
    internal Dictionary<string, string> Origins { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The user's original file name (without extension) a working file descends from.</summary>
    public string OriginalName(string path)
    {
        var p = path;
        while (Origins.TryGetValue(p, out var parent)) p = parent;
        return Path.GetFileNameWithoutExtension(p);
    }
    public string? PasswordFor(string path)
    {
        var p = path;
        while (true)
        {
            if (Passwords.TryGetValue(p, out var pw)) return pw;
            if (!Origins.TryGetValue(p, out var parent)) return null;
            p = parent;
        }
    }
}

public enum StepStatus { Pending, Running, Done, Skipped, Failed, Cancelled }

public sealed class StepResult
{
    public int Index { get; init; }
    public string Title { get; init; } = "";
    public StepStatus Status { get; set; }
    public string Message { get; set; } = "";
    public TimeSpan Duration { get; set; }
    public int Outputs { get; set; }
}

public sealed class WorkflowRunResult
{
    public List<StepResult> Steps { get; } = new();
    public List<string> Outputs { get; } = new();
    public bool Succeeded => Steps.All(s => s.Status is StepStatus.Done or StepStatus.Skipped);
    public bool Cancelled => Steps.Any(s => s.Status == StepStatus.Cancelled);
    public string? Error => Steps.FirstOrDefault(s => s.Status == StepStatus.Failed)?.Message;
}

// ======================================================================== runner

/// <summary>
/// Runs a workflow: each step turns the current list of working files into a new list (files a step doesn't accept pass
/// through). Inputs are never modified — every step writes new files in a private work folder. Results reach the
/// destination only through a Save step (or the final implicit save), and only if every step succeeded: a failure or
/// cancellation leaves the destination untouched and the work folder is deleted.
/// </summary>
public static class WorkflowRunner
{
    public static async Task<WorkflowRunResult> RunAsync(WorkflowDefinition def, IReadOnlyList<string> inputs, WorkflowContext ctx)
    {
        var result = new WorkflowRunResult();
        var steps = def.Steps.Where(s => s.Enabled).ToList();
        if (!steps.Any(s => WorkflowSteps.Find(s.Type)?.IsSave == true)) steps.Add(new WorkflowStep("save"));
        ctx.StepCount = steps.Count;
        for (int i = 0; i < steps.Count; i++)
            result.Steps.Add(new StepResult { Index = i, Title = WorkflowSteps.Find(steps[i].Type)?.Title ?? steps[i].Type, Status = StepStatus.Pending });
        var work = Path.Combine(Path.GetTempPath(), "pdfstudio-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var pendingSaves = new List<(string from, string to)>();
        try
        {
            var current = inputs.Select(Path.GetFullPath).ToList();
            if (current.Count == 0) throw new InvalidOperationException("Choose at least one file.");
            for (int i = 0; i < steps.Count; i++)
            {
                var sr = result.Steps[i];
                var type = WorkflowSteps.Find(steps[i].Type);
                var sw = Stopwatch.StartNew();
                sr.Status = StepStatus.Running;
                try
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (type == null) throw new InvalidOperationException($"Unknown step “{steps[i].Type}”.");
                    if (type.NeedsOcr && ctx.Ocr == null) throw new InvalidOperationException("No offline OCR engine is available on this PC (install a Windows OCR language or Tesseract).");
                    var stepDir = Path.Combine(work, $"step{i + 1}");
                    Directory.CreateDirectory(stepDir);
                    var run = new StepRun { Step = steps[i], Context = ctx, WorkDir = stepDir, StepIndex = i };
                    run.Report(0, type.Title);
                    var accepted = current.Where(f => type.Accepts.Contains(Kind(f))).ToList();
                    var passthrough = current.Except(accepted).ToList();
                    if (type.IsSave)
                    {
                        var dest = DestinationFor(steps[i], ctx);
                        foreach (var f in current) pendingSaves.Add((f, Target(dest, f, steps[i], ctx, pendingSaves)));
                        if (steps[i].GetBool("zip", false) && current.Count > 1)
                        {
                            var zip = Path.Combine(stepDir, PageImageExporter.Sanitize(def.Name) + ".zip");
                            OutputPackaging.Zip(current, zip);
                            pendingSaves.RemoveAll(p => current.Contains(p.from));
                            pendingSaves.Add((zip, PageImageExporter.UniquePath(Path.Combine(dest, Path.GetFileName(zip)))));
                        }
                        sr.Status = StepStatus.Done;
                        sr.Outputs = current.Count;
                        sr.Message = $"{current.Count} file(s) → {dest}";
                    }
                    else if (accepted.Count == 0)
                    {
                        sr.Status = StepStatus.Skipped;
                        sr.Message = "No files this step applies to.";
                    }
                    else
                    {
                        var produced = new List<string>();
                        if (type.Combines && type.RunAll != null)
                        {
                            // A combined file is a new document with its own name (no single original).
                            produced.AddRange(await type.RunAll(run, accepted).ConfigureAwait(false));
                        }
                        else
                        {
                            for (int k = 0; k < accepted.Count; k++)
                            {
                                ctx.Token.ThrowIfCancellationRequested();
                                run.Report(k / (double)accepted.Count, $"{type.Title}: {ctx.OriginalName(accepted[k])} ({k + 1} of {accepted.Count})");
                                var outs = await type.RunOne!(run, accepted[k]).ConfigureAwait(false);
                                foreach (var o in outs) if (!o.Equals(accepted[k], StringComparison.OrdinalIgnoreCase)) ctx.Origins[o] = accepted[k];
                                produced.AddRange(outs);
                            }
                        }
                        current = passthrough.Concat(produced).ToList();
                        sr.Status = StepStatus.Done;
                        sr.Outputs = produced.Count;
                        sr.Message = $"{accepted.Count} file(s) in, {produced.Count} out";
                    }
                }
                catch (OperationCanceledException)
                {
                    sr.Status = StepStatus.Cancelled;
                    sr.Message = "Cancelled";
                    foreach (var rest in result.Steps.Skip(i + 1)) rest.Status = StepStatus.Cancelled;
                    return result;
                }
                catch (Exception ex)
                {
                    sr.Status = StepStatus.Failed;
                    sr.Message = ex is PdfPasswordRequiredException ? "A file is password-protected: add its password, or put an Unlock step first." : ex.Message;
                    foreach (var rest in result.Steps.Skip(i + 1)) rest.Message = "Not run (an earlier step failed).";
                    return result;
                }
                finally { sr.Duration = sw.Elapsed; }
            }
            // Every step succeeded: move results to their destinations.
            foreach (var (from, to) in pendingSaves)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (from.StartsWith(work, StringComparison.OrdinalIgnoreCase)) File.Move(from, to);
                else File.Copy(from, to); // an unmodified input passed straight through
                result.Outputs.Add(to);
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    public static FileKind Kind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => FileKind.Pdf,
        ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" or ".bmp" or ".gif" or ".webp" => FileKind.Image,
        ".doc" or ".docx" or ".rtf" or ".odt" or ".xls" or ".xlsx" or ".ods" or ".csv" or ".ppt" or ".pptx" or ".odp" => FileKind.Office,
        ".html" or ".htm" => FileKind.Html,
        _ => FileKind.Other,
    };

    private static string DestinationFor(WorkflowStep save, WorkflowContext ctx)
    {
        var folder = save.Get("folder");
        if (folder.Length > 0) return Environment.ExpandEnvironmentVariables(folder);
        return ctx.DefaultOutputFolder ?? throw new InvalidOperationException("Choose a folder for the results.");
    }

    private static string Target(string dest, string file, WorkflowStep save, WorkflowContext ctx, List<(string from, string to)> already)
    {
        var pattern = save.Get("name", "{name}");
        var name = PageImageExporter.Sanitize(pattern.Replace("{name}", ctx.OriginalName(file)).Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"))) + Path.GetExtension(file);
        if (WorkflowRunner.Kind(file) == FileKind.Image || Path.GetExtension(file) == ".md")
            name = PageImageExporter.Sanitize(pattern.Replace("{name}", Path.GetFileNameWithoutExtension(file)).Replace("{date}", DateTime.Now.ToString("yyyy-MM-dd"))) + Path.GetExtension(file);
        var path = Path.Combine(dest, name);
        // Never overwrite: existing files and names already claimed by this run get a number.
        int k = 2;
        var stem = Path.GetFileNameWithoutExtension(name);
        while (File.Exists(path) || already.Any(a => a.to.Equals(path, StringComparison.OrdinalIgnoreCase)))
            path = Path.Combine(dest, $"{stem} ({k++}){Path.GetExtension(name)}");
        return path;
    }
}

// ======================================================================== step catalogue

/// <summary>Every step type, each a thin adapter over an existing engine service.</summary>
public static class WorkflowSteps
{
    private static readonly string[] Positions = { "Bottom centre", "Bottom right", "Bottom left", "Top centre", "Top right", "Top left" };
    private static StampPosition Pos(string s) => s switch
    {
        "Bottom right" => StampPosition.BottomRight, "Bottom left" => StampPosition.BottomLeft, "Top centre" => StampPosition.TopCenter,
        "Top right" => StampPosition.TopRight, "Top left" => StampPosition.TopLeft, "Centre" => StampPosition.Center, _ => StampPosition.BottomCenter,
    };

    private static PdfDocument Open(StepRun r, string path) => PdfDocument.Open(path, r.Context.PasswordFor(path));

    private static List<int> Pages(string spec, int count)
    {
        spec = spec.Trim();
        if (spec.Length == 0 || spec.Equals("all", StringComparison.OrdinalIgnoreCase)) return Enumerable.Range(0, count).ToList();
        spec = System.Text.RegularExpressions.Regex.Replace(spec, @"\blast\b", count.ToString(), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return PageRange.Parse(spec, count);
    }

    /// <summary>Opens, edits in memory, saves to a new work file.</summary>
    private static Task<IReadOnlyList<string>> EditPdf(StepRun r, string input, string suffix, Action<PdfDocument> edit)
    {
        var output = r.Out(input, suffix, ".pdf");
        using (var doc = Open(r, input))
        {
            edit(doc);
            doc.Save(output, new SaveOptions { BecomeDocumentPath = false });
        }
        return Task.FromResult<IReadOnlyList<string>>(new[] { output });
    }

    public static readonly IReadOnlyList<WorkflowStepType> All = new List<WorkflowStepType>
    {
        new()
        {
            Id = "merge", Title = "Merge PDFs", Description = "Combine all files into one PDF, in order.", Glyph = "", Combines = true,
            Options = new[] { new StepOption("name", "Merged file name", OptionKind.Text, "Merged") },
            RunAll = (r, inputs) =>
            {
                var output = PageImageExporter.UniquePath(Path.Combine(r.WorkDir, PageImageExporter.Sanitize(r.Step.Get("name", "Merged")) + ".pdf"));
                PageTools.Merge(inputs.Select(i => new MergeInput(i, null, r.Context.PasswordFor(i))).ToList(), output,
                    new Progress<ExportProgress>(p => r.Report((double)p.Done / p.Total, $"Merging {p.CurrentFile}")), r.Token);
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "remove-pages", Title = "Remove pages", Description = "Delete pages by number (e.g. “1, 5-7, last”).", Glyph = "",
            Options = new[] { new StepOption("pages", "Pages to remove", OptionKind.Pages, "", Help: "Leave empty to skip. “last” means the final page.") },
            RunOne = (r, f) =>
            {
                var spec = r.Step.Get("pages");
                if (spec.Trim().Length == 0) return Task.FromResult<IReadOnlyList<string>>(new[] { f });
                return EditPdf(r, f, "", d =>
                {
                    var del = Pages(spec, d.PageCount);
                    if (del.Count >= d.PageCount) throw new InvalidOperationException("That would remove every page.");
                    if (del.Count > 0) d.DeletePages(del);
                });
            },
        },
        new()
        {
            Id = "keep-pages", Title = "Extract pages", Description = "Keep only the listed pages.", Glyph = "",
            Options = new[] { new StepOption("pages", "Pages to keep", OptionKind.Pages, "1") },
            RunOne = (r, f) =>
            {
                var output = r.Out(f, " (extract)", ".pdf");
                using var d = Open(r, f);
                var keep = Pages(r.Step.Get("pages", "1"), d.PageCount);
                if (keep.Count == 0) throw new InvalidOperationException("None of the listed pages exist.");
                d.ExtractPages(keep, output);
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "rotate", Title = "Rotate pages", Description = "Rotate all or some pages.", Glyph = "",
            Options = new[] { new StepOption("angle", "Rotation", OptionKind.Choice, "90° clockwise", new[] { "90° clockwise", "180°", "90° anticlockwise" }), new StepOption("pages", "Pages", OptionKind.Pages, "all") },
            RunOne = (r, f) => EditPdf(r, f, "", d =>
            {
                int turns = r.Step.Get("angle") switch { "180°" => 2, "90° anticlockwise" => 3, _ => 1 };
                d.RotatePages(Pages(r.Step.Get("pages", "all"), d.PageCount), turns);
            }),
        },
        new()
        {
            Id = "page-numbers", Title = "Add page numbers", Description = "Number pages as real text.", Glyph = "",
            Options = new[]
            {
                new StepOption("format", "Format", OptionKind.Choice, "{n}", new[] { "{n}", "Page {n}", "Page {n} of {N}", "{n} / {N}", "- {n} -" }),
                new StepOption("position", "Position", OptionKind.Choice, "Bottom centre", Positions),
                new StepOption("style", "Numbers", OptionKind.Choice, "1, 2, 3", new[] { "1, 2, 3", "i, ii, iii", "I, II, III", "a, b, c", "A, B, C" }),
                new StepOption("start", "Start at", OptionKind.Number, "1"),
                new StepOption("skipFirst", "Don't number the first page", OptionKind.Bool, "false"),
                new StepOption("size", "Font size", OptionKind.Number, "10"),
            },
            RunOne = (r, f) => EditPdf(r, f, "", d => PageTools.AddPageNumbers(d, Enumerable.Range(0, d.PageCount).ToList(), new PageNumberOptions
            {
                Format = r.Step.Get("format", "{n}"), Position = Pos(r.Step.Get("position")), StartAt = r.Step.GetInt("start", 1), SkipFirstPage = r.Step.GetBool("skipFirst", false),
                FontSize = (float)r.Step.GetDouble("size", 10),
                Style = r.Step.Get("style") switch { "i, ii, iii" => NumberStyle.RomanLower, "I, II, III" => NumberStyle.RomanUpper, "a, b, c" => NumberStyle.LetterLower, "A, B, C" => NumberStyle.LetterUpper, _ => NumberStyle.Arabic },
            })),
        },
        new()
        {
            Id = "watermark", Title = "Add watermark", Description = "Stamp text across pages.", Glyph = "",
            Options = new[]
            {
                new StepOption("text", "Text", OptionKind.Text, "CONFIDENTIAL"),
                new StepOption("opacity", "Opacity (%)", OptionKind.Number, "15"),
                new StepOption("rotation", "Rotation (°)", OptionKind.Number, "45"),
                new StepOption("size", "Font size", OptionKind.Number, "60"),
            },
            RunOne = (r, f) => EditPdf(r, f, "", d => PageTools.AddWatermark(d, Enumerable.Range(0, d.PageCount).ToList(), new WatermarkOptions
            {
                Text = r.Step.Get("text", "CONFIDENTIAL"), Opacity = (float)Math.Clamp(r.Step.GetDouble("opacity", 15) / 100, 0.02, 1), RotationDegrees = (float)r.Step.GetDouble("rotation", 45),
                FontSize = (float)r.Step.GetDouble("size", 60),
            })),
        },
        new()
        {
            Id = "compress", Title = "Compress", Description = "Reduce file size (offline).", Glyph = "",
            Options = new[] { new StepOption("preset", "Compression", OptionKind.Choice, "Recommended", new[] { "Extreme", "Recommended", "Low" }) },
            RunOne = (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                var preset = r.Step.Get("preset", "Recommended") switch { "Extreme" => CompressionPreset.Extreme, "Low" => CompressionPreset.Low, _ => CompressionPreset.Recommended };
                PdfCompressor.Compress(f, output, CompressionSettings.For(preset), r.Context.PasswordFor(f), new Progress<CompressionProgress>(p => r.Report((double)p.Page / Math.Max(1, p.PageCount), p.Stage)), r.Token);
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "ocr", Title = "Recognise text (OCR)", Description = "Make scanned pages searchable and selectable (offline).", Glyph = "", NeedsOcr = true,
            Options = new[] { new StepOption("deskew", "Straighten skewed scans", OptionKind.Bool, "true") },
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                using var d = Open(r, f);
                var pages = Enumerable.Range(0, d.PageCount).Where(p => !SearchableLayer.PageHasText(d, p)).ToList();
                var results = new Dictionary<int, OcrPageResult>();
                for (int k = 0; k < pages.Count; k++)
                {
                    r.Token.ThrowIfCancellationRequested();
                    r.Report(k / (double)Math.Max(1, pages.Count), $"Recognising page {pages[k] + 1}");
                    results[pages[k]] = await PageOcr.RecognizePageAsync(d, pages[k], r.Context.Ocr!, r.Context.OcrLanguage, r.Step.GetBool("deskew", true), PageOcr.DefaultDpi, r.Token).ConfigureAwait(false);
                }
                if (results.Count > 0) SearchableLayer.Apply(d, results);
                d.Save(output, new SaveOptions { BecomeDocumentPath = false });
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-word", Title = "Convert to Word", Description = "Editable .docx (OCR for scans).", Glyph = "",
            Options = new[] { new StepOption("mode", "Layout", OptionKind.Choice, "Editable document", new[] { "Editable document", "Preserve layout" }) },
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".docx");
                using var d = Open(r, f);
                await PdfConverter.ToWordAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, new WordConversionOptions
                {
                    Mode = r.Step.Get("mode") == "Preserve layout" ? WordLayoutMode.PreserveLayout : WordLayoutMode.EditableFlow, OcrLanguage = r.Context.OcrLanguage,
                }, r.Context.Ocr, new Progress<ConversionProgress>(p => r.Report((double)p.Page / p.PageCount, p.Stage)), r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-excel", Title = "Convert to Excel", Description = "Tables to .xlsx worksheets.", Glyph = "",
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".xlsx");
                using var d = Open(r, f);
                await PdfConverter.ToExcelAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, r.Context.Ocr, null, r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-pptx", Title = "Convert to PowerPoint", Description = "One editable slide per page.", Glyph = "",
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".pptx");
                using var d = Open(r, f);
                await PdfConverter.ToPowerPointAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, r.Context.Ocr, null, r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-markdown", Title = "Convert to Markdown", Description = "Headings, lists, tables and links as .md.", Glyph = "",
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".md");
                using var d = Open(r, f);
                await MarkdownExport.ToMarkdownAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, new MarkdownOptions { OcrLanguage = r.Context.OcrLanguage }, r.Context.Ocr, null, r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-text", Title = "Extract text", Description = "Plain .txt (OCR for scans).", Glyph = "",
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".txt");
                using var d = Open(r, f);
                await PdfConverter.ToTextAsync(d, Enumerable.Range(0, d.PageCount).ToList(), output, r.Context.Ocr, r.Context.OcrLanguage, null, r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "to-images", Title = "Pages to images", Description = "Render every page as an image.", Glyph = "",
            Options = new[] { new StepOption("format", "Format", OptionKind.Choice, "JPEG", new[] { "JPEG", "PNG", "TIFF", "WebP" }), new StepOption("dpi", "Resolution (dpi)", OptionKind.Number, "150") },
            RunOne = (r, f) =>
            {
                using var d = Open(r, f);
                var fmt = r.Step.Get("format", "JPEG") switch { "PNG" => PageImageFormat.Png, "TIFF" => PageImageFormat.Tiff, "WebP" => PageImageFormat.WebP, _ => PageImageFormat.Jpeg };
                var outs = PageImageExporter.Export(d, Enumerable.Range(0, d.PageCount).ToList(), r.WorkDir, new PageExportOptions
                {
                    Format = fmt, Dpi = Math.Clamp(r.Step.GetInt("dpi", 150), 36, 1200), FileNamePattern = r.Context.OriginalName(f) + " - page {page}",
                }, new Progress<ExportProgress>(p => r.Report((double)p.Done / p.Total, $"Page {p.Done}")), r.Token);
                return Task.FromResult(outs);
            },
        },
        new()
        {
            Id = "images-to-pdf", Title = "Images to PDF", Description = "Combine images into one PDF.", Glyph = "", Combines = true, Accepts = new[] { FileKind.Image },
            Options = new[] { new StepOption("paper", "Page size", OptionKind.Choice, "A4", new[] { "Fit image", "A4", "Letter" }), new StepOption("margin", "Margin (pt)", OptionKind.Number, "0") },
            RunAll = (r, inputs) =>
            {
                var output = PageImageExporter.UniquePath(Path.Combine(r.WorkDir, "Images.pdf"));
                ImagesToPdf.Convert(inputs, output, new ImagesToPdfOptions
                {
                    Paper = r.Step.Get("paper", "A4") switch { "Letter" => PaperSize.Letter, "Fit image" => PaperSize.FitImage, _ => PaperSize.A4 },
                    MarginPt = (float)r.Step.GetDouble("margin", 0),
                });
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "office-to-pdf", Title = "Office to PDF", Description = "Word, Excel and PowerPoint files to PDF.", Glyph = "", Accepts = new[] { FileKind.Office },
            RunOne = async (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                await PdfConverter.OfficeToPdfAsync(f, output, new OfficeConversionOptions(), r.Token).ConfigureAwait(false);
                return new[] { output };
            },
        },
        new()
        {
            Id = "pdfa", Title = "Convert to PDF/A", Description = "Archival PDF/A, checked after conversion.", Glyph = "",
            Options = new[] { new StepOption("level", "Level", OptionKind.Choice, "PDF/A-2b", new[] { "PDF/A-2b", "PDF/A-2u", "PDF/A-3b", "PDF/A-1b" }), new StepOption("strict", "Fail if the result doesn't pass the checks", OptionKind.Bool, "true") },
            RunOne = (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                var level = r.Step.Get("level") switch { "PDF/A-2u" => PdfALevel.A2u, "PDF/A-3b" => PdfALevel.A3b, "PDF/A-1b" => PdfALevel.A1b, _ => PdfALevel.A2b };
                var res = PdfAConverter.Convert(f, output, level, r.Context.PasswordFor(f), null, r.Token);
                bool failed = res.Validation.ExternalPassed == false || res.Validation.ExternalPassed == null && !res.Validation.InternalChecksPassed;
                if (failed && r.Step.GetBool("strict", true)) throw new InvalidOperationException(res.Validation.Verdict + " " + string.Join(" ", res.Validation.Issues.Where(i => i.Severity == PdfAIssueSeverity.Error).Take(3).Select(i => i.Message)));
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "repair", Title = "Repair", Description = "Rebuild damaged PDFs (originals untouched).", Glyph = "",
            RunOne = (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                var rep = PdfRepair.Repair(f, output, r.Context.PasswordFor(f), null, r.Token);
                if (rep.Outcome == RepairOutcome.Failed) throw new InvalidOperationException("Nothing could be recovered from " + Path.GetFileName(f) + ".");
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "protect", Title = "Protect with password", Description = "AES-256 encryption.", Glyph = "",
            Options = new[] { new StepOption("password", "Password", OptionKind.Password), new StepOption("allowPrint", "Allow printing", OptionKind.Bool, "true"), new StepOption("allowCopy", "Allow copying text", OptionKind.Bool, "false") },
            RunOne = (r, f) =>
            {
                var pw = r.Step.Get("password");
                if (pw.Length < 4) throw new InvalidOperationException("Set a password of at least 4 characters for the Protect step.");
                var output = r.Out(f, "", ".pdf");
                PdfSecurity.SetPassword(f, output, new PasswordOptions { OpenPassword = pw, AllowPrinting = r.Step.GetBool("allowPrint", true), AllowCopying = r.Step.GetBool("allowCopy", false) }, r.Context.PasswordFor(f));
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "unlock", Title = "Remove password", Description = "Uses the document's password you provide.", Glyph = "",
            Options = new[] { new StepOption("password", "Password", OptionKind.Password, Help: "Leave empty to use the password entered when the workflow starts.") },
            RunOne = (r, f) =>
            {
                var pw = r.Step.Get("password") is { Length: > 0 } p ? p : r.Context.PasswordFor(f);
                if (!PdfSecurity.IsProtected(f)) return Task.FromResult<IReadOnlyList<string>>(new[] { f });
                if (string.IsNullOrEmpty(pw)) throw new InvalidOperationException($"{Path.GetFileName(f)} is protected: enter its password.");
                var output = r.Out(f, "", ".pdf");
                PdfSecurity.RemovePassword(f, output, pw);
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "strip-metadata", Title = "Remove metadata", Description = "Clear author, title, keywords and XMP.", Glyph = "",
            RunOne = (r, f) =>
            {
                var output = r.Out(f, "", ".pdf");
                File.Copy(f, output);
                PdfSecurity.StripMetadata(output, r.Context.PasswordFor(f));
                return Task.FromResult<IReadOnlyList<string>>(new[] { output });
            },
        },
        new()
        {
            Id = "flatten", Title = "Flatten forms and annotations", Description = "Make fields and markup part of the page.", Glyph = "",
            RunOne = (r, f) => EditPdf(r, f, "", d => d.FlattenPages(Enumerable.Range(0, d.PageCount).ToList())),
        },
        new()
        {
            Id = "split", Title = "Split", Description = "Split into separate PDFs.", Glyph = "",
            Options = new[] { new StepOption("every", "Pages per file", OptionKind.Number, "1") },
            RunOne = (r, f) =>
            {
                using var d = Open(r, f);
                d.DisplayName = r.Context.OriginalName(f);
                var outs = PageTools.Split(d, r.WorkDir, PageTools.SplitMode.EveryNPages, Math.Max(1, r.Step.GetInt("every", 1)), null, 0, null, r.Token);
                return Task.FromResult(outs);
            },
        },
        new()
        {
            Id = "save", Title = "Save results", Description = "Write the results to a folder (never overwrites).", Glyph = "", IsSave = true,
            Accepts = new[] { FileKind.Pdf, FileKind.Image, FileKind.Office, FileKind.Html, FileKind.Other },
            Options = new[]
            {
                new StepOption("folder", "Folder", OptionKind.Folder, "", Help: "Empty: ask when the workflow runs."),
                new StepOption("name", "File name", OptionKind.Text, "{name}", Help: "{name} = original name, {date} = today."),
                new StepOption("zip", "Put several results in one ZIP", OptionKind.Bool, "false"),
            },
        },
    };

    public static WorkflowStepType? Find(string id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>Defaults for a newly added step.</summary>
    public static WorkflowStep Create(string id)
    {
        var t = Find(id) ?? throw new ArgumentException(id);
        var s = new WorkflowStep { Type = id };
        foreach (var o in t.Options) if (o.Default.Length > 0) s.Options[o.Key] = o.Default;
        return s;
    }
}

// ======================================================================== templates & storage

public static class WorkflowTemplates
{
    public static IReadOnlyList<WorkflowDefinition> BuiltIn { get; } = new List<WorkflowDefinition>
    {
        new()
        {
            Id = "builtin-email", BuiltIn = true, Name = "Prepare PDF for email", Icon = "",
            Description = "Merge the selected PDFs, remove unwanted pages, number the pages and compress to a small file.",
            Steps = { new("merge", ("name", "Combined")), new("remove-pages", ("pages", "")), new("page-numbers", ("format", "Page {n} of {N}"), ("position", "Bottom centre")), new("compress", ("preset", "Recommended")), new("save") },
        },
        new()
        {
            Id = "builtin-scans-word", BuiltIn = true, Name = "Convert scanned documents to Word", Icon = "",
            Description = "Recognise text in each scanned PDF and export an editable Word document for each.",
            Steps = { new("ocr", ("deskew", "true")), new("to-word", ("mode", "Editable document")), new("save") },
        },
        new()
        {
            Id = "builtin-searchable", BuiltIn = true, Name = "Scans to searchable PDF", Icon = "",
            Description = "Combine photos or scanned images into one PDF, make it searchable and compress it.",
            Steps = { new("images-to-pdf", ("paper", "A4")), new("ocr", ("deskew", "true")), new("compress", ("preset", "Recommended")), new("save") },
        },
        new()
        {
            Id = "builtin-archive", BuiltIn = true, Name = "Archive as PDF/A", Icon = "",
            Description = "Repair each file if needed and convert it to PDF/A-2b for long-term archiving.",
            Steps = { new("repair"), new("pdfa", ("level", "PDF/A-2b"), ("strict", "true")), new("save", ("name", "{name} (PDF-A)")) },
        },
        new()
        {
            Id = "builtin-share", BuiltIn = true, Name = "Share confidentially", Icon = "",
            Description = "Watermark as confidential, remove metadata and protect with a password.",
            Steps = { new("watermark", ("text", "CONFIDENTIAL")), new("strip-metadata"), new("protect", ("allowPrint", "true"), ("allowCopy", "false")), new("save") },
        },
        new()
        {
            Id = "builtin-markdown", BuiltIn = true, Name = "PDFs to Markdown notes", Icon = "",
            Description = "Convert each PDF to Markdown with headings, lists, tables and links (OCR for scans).",
            Steps = { new("to-markdown"), new("save", ("zip", "false")) },
        },
    };
}

/// <summary>User workflows as JSON in the app data folder. Built-in templates are read-only (duplicate to edit).</summary>
public sealed class WorkflowStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public List<WorkflowDefinition> User { get; private set; } = new();

    public WorkflowStore(string? path = null)
    {
        _path = path ?? Path.Combine(Services.AppSettings.AppDataFolder, "workflows.json");
        Load();
    }

    public IEnumerable<WorkflowDefinition> All => User.Concat(WorkflowTemplates.BuiltIn);

    public void Load()
    {
        try { User = File.Exists(_path) ? JsonSerializer.Deserialize<List<WorkflowDefinition>>(File.ReadAllText(_path), Json) ?? new() : new(); }
        catch { User = new(); }
        foreach (var w in User) w.BuiltIn = false;
    }

    public void Save(WorkflowDefinition w)
    {
        if (w.BuiltIn) throw new InvalidOperationException("Built-in workflows can't be changed; duplicate it first.");
        w.Modified = DateTime.Now;
        int i = User.FindIndex(x => x.Id == w.Id);
        if (i >= 0) User[i] = w; else User.Insert(0, w);
        Persist();
    }

    public void Delete(string id) { User.RemoveAll(x => x.Id == id); Persist(); }

    public WorkflowDefinition Duplicate(WorkflowDefinition w)
    {
        var c = w.Clone(UniqueName(w.Name + " (copy)"));
        Save(c);
        return c;
    }

    public string UniqueName(string name)
    {
        var n = name; int k = 2;
        while (All.Any(w => w.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) n = $"{name} {k++}";
        return n;
    }

    private void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(User, Json));
        File.Move(tmp, _path, true);
    }
}
