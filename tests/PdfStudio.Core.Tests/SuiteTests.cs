using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Presentation;
using PdfStudio.Core.Tools;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

/// <summary>Proof tests for the i ♡ tools additions, on real files.</summary>
public class SuiteTests
{
    private readonly ITestOutputHelper _out;
    public SuiteTests(ITestOutputHelper o) => _out = o;

    // ------------------------------------------------------------------ Repair

    [Fact]
    public void Repair_recovers_truncated_prefixed_and_broken_xref_files_and_salvages_unopenable_ones()
    {
        var good = File.ReadAllBytes(Fixtures.Path("word_export.pdf"));
        string original;
        using (var d = PdfDocument.Open(Fixtures.Path("word_export.pdf"))) original = Fixtures.Squash(d.GetPageText(0));

        // 1. Truncated download: everything from the cross-reference table on is missing.
        var truncated = Fixtures.Temp("damaged-truncated.pdf");
        int xrefAt = Encoding.Latin1.GetString(good).LastIndexOf("xref", StringComparison.Ordinal);
        File.WriteAllBytes(truncated, good[..(xrefAt - 3)]);
        var r1 = PdfRepair.Repair(truncated, Fixtures.Temp("repaired-truncated.pdf"));
        _out.WriteLine(r1.ToText());
        Assert.Contains(r1.Findings, f => f.Contains("end-of-file"));
        Assert.True(r1.PagesRecovered >= 1);
        using (var d = PdfDocument.Open(r1.OutputPath!)) Assert.Equal(original, Fixtures.Squash(d.GetPageText(0)));

        // 1b. Truncated deeper (objects lost): whatever still loads is recovered and the loss is reported.
        var deep = Fixtures.Temp("damaged-deep.pdf");
        File.WriteAllBytes(deep, good[..(int)(good.Length * 0.6)]);
        var r1b = PdfRepair.Repair(deep, Fixtures.Temp("repaired-deep.pdf"));
        _out.WriteLine(r1b.ToText());
        Assert.NotEqual(RepairOutcome.Failed, r1b.Outcome);

        // 2. Junk before the header (e.g. an email/HTTP wrapper saved with the file).
        var prefixed = Fixtures.Temp("damaged-prefixed.pdf");
        File.WriteAllBytes(prefixed, Encoding.ASCII.GetBytes("Content-Type: application/pdf\r\n\r\n").Concat(good).ToArray());
        var r2 = PdfRepair.Repair(prefixed, Fixtures.Temp("repaired-prefixed.pdf"));
        Assert.Contains(r2.Findings, f => f.Contains("before the PDF header"));
        Assert.Equal(r2.PagesInFile, r2.PagesRecovered);

        // 3. Wrong startxref offset.
        var s = Encoding.Latin1.GetString(good);
        int sx = s.LastIndexOf("startxref", StringComparison.Ordinal);
        var badXref = s[..sx] + "startxref\n123\n%%EOF\n";
        var broken = Fixtures.Temp("damaged-xref.pdf");
        File.WriteAllBytes(broken, Encoding.Latin1.GetBytes(badXref));
        var r3 = PdfRepair.Repair(broken, Fixtures.Temp("repaired-xref.pdf"));
        Assert.Contains(r3.Findings, f => f.Contains("cross-reference"));
        Assert.Equal(r3.PagesInFile, r3.PagesRecovered);
        Assert.Equal(RepairOutcome.Repaired, r3.Outcome);

        // 4. Header, catalog and xref destroyed: salvage the JPEG and the content-stream text.
        var bytes = (byte[])good.Clone();
        for (int i = 0; i < 16; i++) bytes[i] = (byte)'#';
        var tailStart = s.LastIndexOf("xref", StringComparison.Ordinal);
        for (int i = Math.Max(0, tailStart - 2000); i < bytes.Length; i++) bytes[i] = (byte)'#';
        // Also wipe every "obj" keyword so no object can be parsed.
        var t = Encoding.Latin1.GetString(bytes).Replace(" obj", " xxx").Replace("endobj", "endxxx");
        var ruined = Fixtures.Temp("damaged-ruined.pdf");
        File.WriteAllBytes(ruined, Encoding.Latin1.GetBytes(t));
        var r4 = PdfRepair.Repair(ruined, Fixtures.Temp("repaired-ruined.pdf"));
        _out.WriteLine(r4.ToText());
        Assert.Equal(RepairOutcome.SalvagedContentOnly, r4.Outcome);
        Assert.True(r4.ImagesRecovered >= 1, "the embedded JPEG photo should be salvaged");
        Assert.NotEmpty(r4.Losses);
        using (var d = PdfDocument.Open(r4.OutputPath!)) Assert.True(d.PageCount >= 1);

        // Never overwrites the original.
        Assert.Throws<ArgumentException>(() => PdfRepair.Repair(truncated, truncated));
    }

    // ------------------------------------------------------------------ PDF/A

    [Theory]
    [InlineData("reportlab.pdf", PdfALevel.A2b)]
    [InlineData("reportlab.pdf", PdfALevel.A2u)]
    [InlineData("word_export.pdf", PdfALevel.A2b)]
    [InlineData("word_export.pdf", PdfALevel.A3b)]
    public void PdfA_conversion_embeds_fonts_adds_intent_and_metadata_and_keeps_content(string file, PdfALevel level)
    {
        var src = Fixtures.Path(file);
        var dst = Fixtures.Temp($"pdfa-{level}-{file}");
        var result = PdfAConverter.Convert(src, dst, level);
        foreach (var f in result.Fixes) _out.WriteLine("fix: " + f);
        foreach (var i in result.Validation.Issues) _out.WriteLine($"issue {i.Rule}: {i.Message}");
        _out.WriteLine(result.Validation.Verdict);
        Assert.True(result.Validation.InternalChecksPassed);
        Assert.DoesNotContain(result.Fixes, f => f.StartsWith("WARNING"));
        // Never called compliant without veraPDF.
        if (result.Validation.ExternalPassed == null) Assert.Contains("not certified", result.Validation.Verdict);
        using var a = PdfDocument.Open(src);
        using var b = PdfDocument.Open(dst);
        Assert.Equal(a.PageCount, b.PageCount);
        for (int p = 0; p < a.PageCount; p++) Assert.Equal(Fixtures.Squash(a.GetPageText(p)), Fixtures.Squash(b.GetPageText(p)));
        // Appearance preserved (metric-compatible fonts: tiny differences only).
        var cmp = PdfCompare.Compare(a, b);
        Assert.All(cmp, c => Assert.True(c.VisualDifference < 0.03, $"page {c.PageA + 1} changed visually by {c.VisualDifference:P1}"));
        Assert.NotNull(SKColorSpace.CreateIcc(IccProfiles.Srgb()));
    }

    [Fact]
    public void PdfA_validator_reports_problems_in_ordinary_pdfs()
    {
        var v = PdfAValidator.Validate(Fixtures.Path("reportlab.pdf"), PdfALevel.A2b);
        Assert.False(v.InternalChecksPassed);
        Assert.Contains(v.Issues, i => i.Message.Contains("isn't embedded"));
        Assert.Contains(v.Issues, i => i.Message.Contains("output intent"));
        Assert.Contains(v.Issues, i => i.Message.Contains("XMP"));
    }

    // ------------------------------------------------------------------ HTML → PDF → Markdown

    private const string Html = """
        <!doctype html><html><head><meta charset="utf-8"><title>Report</title>
        <style>body{font-family:Arial,sans-serif;font-size:12pt} h1{font-size:28pt} h2{font-size:18pt} table{border-collapse:collapse} td,th{border:1px solid #888;padding:4px 10px}</style></head>
        <body><h1>Quarterly Report</h1>
        <p>Sales grew strongly this quarter. See the <a href="https://example.com/details">full details</a> online.</p>
        <h2>Highlights</h2>
        <ul><li>Revenue up twelve percent</li><li>Two new offices opened</li><li>Customer satisfaction at record level</li></ul>
        <h2>Figures</h2>
        <table><tr><th>Region</th><th>Q1</th><th>Q2</th></tr><tr><td>North</td><td>120</td><td>140</td></tr><tr><td>South</td><td>95</td><td>130</td></tr><tr><td>West</td><td>80</td><td>88</td></tr></table>
        <p>Contact: https://example.org/contact for questions.</p>
        </body></html>
        """;

    [Fact]
    public async Task Html_to_pdf_respects_paper_and_markdown_keeps_structure_and_links()
    {
        if (HtmlToPdf.FindBrowser() == null) { _out.WriteLine("No Edge/Chrome/Chromium on this machine; HTML to PDF not exercised."); return; }
        var html = Fixtures.Temp("report.html");
        await File.WriteAllTextAsync(html, Html);
        var pdf = Fixtures.Temp("report-from-html.pdf");
        await HtmlToPdf.ConvertAsync(html, pdf, new HtmlToPdfOptions { Paper = HtmlPaper.Letter, Landscape = true, MarginMm = 15 });
        using var doc = PdfDocument.Open(pdf);
        var page = doc.GetPage(0);
        Assert.Equal(792, page.Width, 1);
        Assert.Equal(612, page.Height, 1);
        Assert.Contains("Quarterly Report", doc.GetPageText(0));
        Assert.Contains(doc.GetLinks(0), l => l.Uri == "https://example.com/details");

        var mdPath = Fixtures.Temp("report.md");
        var md = await MarkdownExport.ToMarkdownAsync(doc, Enumerable.Range(0, doc.PageCount).ToList(), mdPath, new MarkdownOptions());
        _out.WriteLine(md);
        Assert.Matches(@"(?m)^# Quarterly Report", md);
        Assert.Matches(@"(?m)^##+ Highlights", md);
        Assert.Matches(@"(?m)^- Revenue up twelve percent", md);
        Assert.Contains("[full details](https://example.com/details)", md);
        Assert.Contains("<https://example.org/contact>", md);
        Assert.Matches(@"\|\s*North\s*\|\s*120\s*\|\s*140\s*\|", md);
    }

    // ------------------------------------------------------------------ Security

    [Fact]
    public void Unlock_requires_the_real_password_and_removes_protection()
    {
        var locked = Fixtures.Temp("unlock-src.pdf");
        PdfSecurity.SetPassword(Fixtures.Path("word_export.pdf"), locked, new PasswordOptions { OpenPassword = "open-123", OwnerPassword = "owner-456" });
        Assert.True(PdfSecurity.IsProtected(locked));
        var unlocked = Fixtures.Temp("unlocked.pdf");
        Assert.Throws<UnauthorizedAccessException>(() => PdfSecurity.RemovePassword(locked, unlocked, "wrong"));
        PdfSecurity.RemovePassword(locked, unlocked, "owner-456");
        Assert.False(PdfSecurity.IsProtected(unlocked));
        using var d = PdfDocument.Open(unlocked);
        Assert.False(d.IsEncrypted);
        Assert.False(string.IsNullOrWhiteSpace(d.GetPageText(0)));
    }

    // ------------------------------------------------------------------ Forms

    [Fact]
    public void Flat_form_fields_are_detected_created_filled_and_saved()
    {
        var flat = Fixtures.Path("flat_form.pdf");
        List<NewFormField> found;
        using (var d = PdfDocument.Open(flat)) found = FormFieldDetector.Detect(d, 0);
        foreach (var f in found) _out.WriteLine($"{f.Kind} “{f.Name}” {f.Rect} ({f.DetectedFrom})");
        Assert.Contains(found, f => f.Kind == NewFieldKind.Text && f.Name.StartsWith("Full name"));
        Assert.Contains(found, f => f.Kind == NewFieldKind.Text && f.Name.StartsWith("Email"));
        Assert.Contains(found, f => f.Kind == NewFieldKind.Text && f.Name.StartsWith("Address") && f.Multiline);
        Assert.Contains(found, f => f.Kind == NewFieldKind.CheckBox && f.Name.Contains("agree"));
        Assert.Contains(found, f => f.Kind == NewFieldKind.CheckBox && f.Name.Contains("newsletter"));

        var extra = new List<NewFormField>(found)
        {
            new() { Kind = NewFieldKind.Dropdown, PageIndex = 0, Rect = new RectF(300, 500, 450, 520), Name = "Plan", Options = new[] { "Basic", "Standard", "Premium" } },
            new() { Kind = NewFieldKind.Radio, PageIndex = 0, Rect = new RectF(300, 460, 314, 474), Group = "Contact", Value = "Email" },
            new() { Kind = NewFieldKind.Radio, PageIndex = 0, Rect = new RectF(360, 460, 374, 474), Group = "Contact", Value = "Phone" },
        };
        var fillable = Fixtures.Temp("fillable.pdf");
        FormBuilder.AddFields(flat, fillable, extra);

        var filled = Fixtures.Temp("filled.pdf");
        using (var d = PdfDocument.Open(fillable))
        {
            Assert.NotEqual(0, d.FormType);
            var fields = FormFiller.GetFields(d, 0);
            foreach (var f in fields) _out.WriteLine($"field {f.TypeName} {f.Name}");
            Assert.Contains(fields, f => f.Type == Pdfium.Native.FormFieldTextField && f.Name.StartsWith("Full name"));
            Assert.Equal(2, fields.Count(f => f.Type == Pdfium.Native.FormFieldCheckBox));
            Assert.Equal(2, fields.Count(f => f.Type == Pdfium.Native.FormFieldRadioButton));
            Assert.Contains(fields, f => f.Type == Pdfium.Native.FormFieldComboBox && f.Options.Count == 3);
            FormFiller.SetText(d, 0, fields.First(f => f.Name.StartsWith("Full name")), "Ada Lovelace");
            FormFiller.Click(d, 0, fields.First(f => f.Type == Pdfium.Native.FormFieldCheckBox));
            FormFiller.Select(d, 0, fields.First(f => f.Type == Pdfium.Native.FormFieldComboBox), 2);
            d.Save(filled, new SaveOptions { BecomeDocumentPath = false });
        }
        using (var d = PdfDocument.Open(filled))
        {
            var fields = FormFiller.GetFields(d, 0);
            Assert.Equal("Ada Lovelace", fields.First(f => f.Name.StartsWith("Full name")).Value);
            Assert.Contains(fields, f => f.Type == Pdfium.Native.FormFieldCheckBox && f.Checked);
            Assert.Equal("Premium", fields.First(f => f.Type == Pdfium.Native.FormFieldComboBox).Value);
        }
    }

    // ------------------------------------------------------------------ Page tools

    [Fact]
    public void Page_numbers_styles_exclusions_and_positioned_watermark()
    {
        using var doc = PageTools.CreateBlank(5, 595, 842);
        PageTools.AddPageNumbers(doc, Enumerable.Range(0, 5).ToList(), new PageNumberOptions
        {
            Format = "Page {n} of {N}", Style = NumberStyle.RomanLower, Excluded = new HashSet<int> { 0 }, CountExcludedPages = false, Position = StampPosition.TopRight,
        });
        Assert.DoesNotContain("Page", doc.GetPageText(0));
        Assert.Contains("Page i of iv", doc.GetPageText(1));
        Assert.Contains("Page iv of iv", doc.GetPageText(4));
        var top = doc.GetChars(1).First(c => c.Ch == 'P');
        Assert.True(top.Box.Bottom > 780 && top.Box.Left > 450, "top-right position");

        PageTools.AddWatermark(doc, new[] { 2 }, new WatermarkOptions { Text = "DRAFT", Position = StampPosition.BottomLeft, RotationDegrees = 0, Font = "Times-Roman" });
        var d = doc.GetChars(2).First(c => c.Ch == 'D');
        Assert.True(d.Box.Left < 100 && d.Box.Bottom < 100, "bottom-left watermark");
        Assert.DoesNotContain("DRAFT", doc.GetPageText(3));
    }

    [Fact]
    public void Merge_with_page_ranges_split_extract_and_zip()
    {
        var outPath = Fixtures.Temp("merged-ranges.pdf");
        PageTools.Merge(new[] { new MergeInput(Fixtures.Path("reportlab.pdf"), "2-3"), new MergeInput(Fixtures.Path("word_export.pdf"), "1") }, outPath);
        using var merged = PdfDocument.Open(outPath);
        Assert.Equal(3, merged.PageCount);
        using (var r = PdfDocument.Open(Fixtures.Path("reportlab.pdf"))) Assert.Equal(Fixtures.Squash(r.GetPageText(1)), Fixtures.Squash(merged.GetPageText(0)));

        var folder = Fixtures.Temp("split-out");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var one = PageTools.Split(merged, folder, PageTools.SplitMode.ExtractToOneFile, ranges: "1, 3");
        Assert.Single(one);
        using (var e = PdfDocument.Open(one[0])) Assert.Equal(2, e.PageCount);
        var each = PageTools.Split(merged, folder, PageTools.SplitMode.EveryNPages, 1);
        Assert.Equal(3, each.Count);
        var zip = OutputPackaging.Zip(each, Fixtures.Temp("split.zip"));
        using var za = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Equal(3, za.Entries.Count);
    }

    [Fact]
    public void Compare_report_is_a_valid_word_document_listing_changes()
    {
        var a = Fixtures.Path("word_export.pdf");
        var bPath = Fixtures.Temp("compare-b.pdf");
        using (var d = PdfDocument.Open(a))
        {
            var block = TextEditor.GetBlocks(d, 0).First(b => b.Text.Length > 30);
            var res = TextEditor.ReplaceText(d, 0, block, block.Text.Replace(block.Text.Split(' ')[1], "CHANGED"));
            var after = d.GetPageText(0);
            _out.WriteLine($"replace: {res.Font.Description} | {res.Warning} | after: {after[..Math.Min(300, after.Length)]}");
            d.Save(bPath, new SaveOptions { BecomeDocumentPath = false });
        }
        using var da = PdfDocument.Open(a);
        using var db = PdfDocument.Open(bPath);
        var results = PdfCompare.Compare(da, db);
        var docx = Fixtures.Temp("compare-report.docx");
        PdfCompare.WriteReport(results, "Original", "Edited", docx);
        using (var w = WordprocessingDocument.Open(docx, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(w));
            Assert.Contains("CHANGED", w.MainDocumentPart!.Document.InnerText);
        }
        var md = Fixtures.Temp("compare-report.md");
        PdfCompare.WriteReport(results, "Original", "Edited", md);
        Assert.Contains("**+CHANGED**", File.ReadAllText(md));
    }

    // ------------------------------------------------------------------ Progressive page sizes (huge files on slow disks)

    [Fact]
    public async Task Progressive_open_reads_first_pages_now_and_the_rest_in_the_background()
    {
        // 40 pages: A4 portrait, with A3 landscape pages mixed in.
        var path = Fixtures.Temp("mixed-sizes.pdf");
        using (var d = PdfDocument.CreateNew())
        {
            for (int i = 0; i < 40; i++) { if (i % 7 == 5) d.InsertBlankPage(i, 1191, 842); else d.InsertBlankPage(i, 595, 842); }
            d.Save(path, new SaveOptions { BecomeDocumentPath = false });
        }
        int oldMin = PdfDocument.ProgressiveMinExact, oldBudget = PdfDocument.ProgressiveBudgetMs;
        PdfDocument.ProgressiveMinExact = 2; PdfDocument.ProgressiveBudgetMs = 0;
        try
        {
            var sizesChanged = new TaskCompletionSource();
            using var doc = PdfDocument.Open(path, null, progressivePageSizes: true);
            doc.Changed += (_, e) => { if (e.Kind == PageChangeKind.Sizes) sizesChanged.TrySetResult(); };
            Assert.Equal(40, doc.PageCount);
            // Asking for a specific page always gives its exact size, even before the background pass reaches it.
            Assert.Equal(1191, doc.GetPage(33).Width, 1);
            for (int i = 0; i < 200 && !doc.PageSizesComplete; i++) await Task.Delay(10);
            Assert.True(doc.PageSizesComplete);
            var pages = doc.Pages;
            for (int i = 0; i < 40; i++)
            {
                Assert.False(pages[i].IsProvisional);
                Assert.Equal(i % 7 == 5 ? 1191 : 595, pages[i].Width, 1);
            }
            // A viewer attached during the background pass is told to re-layout (one attached later reads the final sizes).
            await Task.WhenAny(sizesChanged.Task, Task.Delay(500));
            using (var b = doc.RenderPage(12, 0.2)) Assert.NotNull(b);
        }
        finally { PdfDocument.ProgressiveMinExact = oldMin; PdfDocument.ProgressiveBudgetMs = oldBudget; }
    }

    // ------------------------------------------------------------------ Office options

    [Fact]
    public async Task PowerPoint_to_pdf_keeps_only_selected_slides()
    {
        if (PdfConverter.FindLibreOffice() == null && !OperatingSystem.IsWindows()) { _out.WriteLine("No LibreOffice: not exercised."); return; }
        var design = TemplateLibrary.Get("minimal-modern");
        var comp = new SlideComposer(design);
        var slides = new[] { "Alpha slide", "Bravo slide", "Charlie slide" }.Select((t, i) => comp.Compose(new SlideContent { Layout = SlideLayouts.Title, Title = t }, i + 1, 3)).ToList();
        var pptx = Fixtures.Temp("three-slides.pptx");
        PptxWriter.Write(slides, pptx, design.ToTheme());
        Assert.Equal(3, PdfConverter.SlideCount(pptx));
        var pdf = Fixtures.Temp("slides-1-3.pdf");
        OfficeConversionResult r;
        try { r = await PdfConverter.OfficeToPdfAsync(pptx, pdf, new OfficeConversionOptions { Slides = new[] { 1, 3 } }); }
        catch (InvalidOperationException ex) { _out.WriteLine("No converter: " + ex.Message); return; }
        _out.WriteLine("engine: " + r.Engine);
        using var d = PdfDocument.Open(pdf);
        Assert.Equal(2, d.PageCount);
        Assert.Contains("Alpha", d.GetPageText(0));
        Assert.Contains("Charlie", d.GetPageText(1));
        Assert.True(d.GetPage(0).Width > d.GetPage(0).Height, "slide proportions kept");
    }
}
