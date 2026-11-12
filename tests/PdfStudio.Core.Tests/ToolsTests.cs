using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Presentation;
using PdfStudio.Core.Tools;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

public class ToolsTests
{
    private readonly ITestOutputHelper _out;
    public ToolsTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Password_and_metadata_round_trip()
    {
        var src = Fixtures.Path("word_export.pdf");
        // Metadata: write with PDFsharp, read back through PDFium.
        var meta = Fixtures.Temp("meta.pdf");
        PdfSecurity.WriteMetadata(src, meta, new PdfMetadata { Title = "Quarterly Ünïcode report", Author = "Test Author", Subject = "S", Keywords = "a, b" });
        using (var d = PdfDocument.Open(meta))
        {
            var m = PdfSecurity.ReadMetadata(d);
            Assert.Equal("Quarterly Ünïcode report", m.Title);
            Assert.Equal("Test Author", m.Author);
            Assert.Equal("a, b", m.Keywords);
            using var orig = PdfDocument.Open(src);
            Assert.Equal(Fixtures.Squash(orig.GetPageText(0)), Fixtures.Squash(d.GetPageText(0)));
        }
        // Strip.
        var stripped = Fixtures.Temp("stripped.pdf");
        File.Copy(meta, stripped, true);
        PdfSecurity.StripMetadata(stripped);
        using (var d = PdfDocument.Open(stripped)) Assert.Null(PdfSecurity.ReadMetadata(d).Title);
        // AES-256 password: PDFium refuses without it, opens with it, text intact.
        var locked = Fixtures.Temp("locked.pdf");
        PdfSecurity.SetPassword(src, locked, new PasswordOptions { OpenPassword = "s3cret-Pw", OwnerPassword = "owner-Pw" });
        Assert.ThrowsAny<Exception>(() => PdfDocument.Open(locked));
        using (var d = PdfDocument.Open(locked, "s3cret-Pw"))
        {
            Assert.True(d.IsEncrypted);
            Assert.Equal(PdfDocument.Open(src).PageCount, d.PageCount);
            Assert.False(string.IsNullOrWhiteSpace(d.GetPageText(0)));
        }
        // Dates.
        Assert.Equal(new DateTimeOffset(2024, 1, 31, 9, 30, 0, TimeSpan.FromHours(1)).LocalDateTime, PdfSecurity.ParsePdfDate("D:20240131093000+01'00'"));
        Assert.Equal(new DateTime(2023, 5, 1), PdfSecurity.ParsePdfDate("D:20230501"));
        Assert.Null(PdfSecurity.ParsePdfDate("garbage"));
    }

    [Fact]
    public void Compression_presets_estimate_and_reduce_with_text_preserved()
    {
        var src = Fixtures.Path("word_export.pdf");
        var est = PdfCompressor.Estimate(src, new[] { CompressionSettings.Extreme, CompressionSettings.Recommended, CompressionSettings.Low });
        foreach (var e in est) _out.WriteLine($"{e.Level}: {e.OriginalBytes / 1024} KB → est {e.EstimatedBytes / 1024} KB ({e.ReductionPercent:0}%), images {e.ImagesAffected}, trials {e.FromTrials}");
        foreach (var preset in new[] { CompressionSettings.Extreme, CompressionSettings.Recommended, CompressionSettings.Low })
        {
            var outPath = Fixtures.Temp($"compressed_{preset.Level}.pdf");
            var r = PdfCompressor.Compress(src, outPath, preset);
            var e = est.Single(x => x.Level == preset.Level);
            _out.WriteLine($"{preset.Level}: actual {r.OutputBytes / 1024} KB ({r.ReductionPercent:0}%), recompressed {r.ImagesRecompressed}, estimate error {(e.EstimatedBytes - r.OutputBytes) * 100.0 / r.OutputBytes:0}%");
            using var d = PdfDocument.Open(outPath);
            Assert.Contains("Children create their own meals", Fixtures.Squash(d.GetPageText(0)));
            Assert.True(r.OutputBytes <= r.OriginalBytes);
        }
        Assert.Throws<InvalidOperationException>(() => PdfCompressor.Compress(src, src, CompressionSettings.Recommended));
        Assert.True(new FileInfo(Fixtures.Temp("compressed_Extreme.pdf")).Length < new FileInfo(Fixtures.Temp("compressed_Low.pdf")).Length);
    }

    [Fact]
    public void Pages_to_images_all_formats_and_zip()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        foreach (var f in Enum.GetValues<PageImageFormat>())
        {
            var bytes = PageImageExporter.RenderEncoded(doc, 0, new PageExportOptions { Format = f, Dpi = 72 });
            if (f == PageImageFormat.Tiff)
            {
                Assert.Equal((byte)'I', bytes[0]);
                using var codec = SKCodec.Create(new SKMemoryStream(bytes));
                _out.WriteLine("TIFF decodable by Skia: " + (codec != null));
            }
            else
            {
                using var bmp = SKBitmap.Decode(bytes);
                Assert.InRange(bmp.Width, 594, 596);
            }
        }
        var zip = Fixtures.Temp("pages.zip");
        PageImageExporter.Export(doc, new[] { 0, 1, 2 }, zip, new PageExportOptions { Zip = true, Dpi = 50 });
        using var za = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Equal(3, za.Entries.Count);
    }

    [Fact]
    public void Embedded_images_are_real_resources()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var list = EmbeddedImageExtractor.Scan(doc, Enumerable.Range(0, doc.PageCount));
        foreach (var i in list) _out.WriteLine(i.Description);
        Assert.Equal(2, list.Count);
        var jpg = list.Single(i => i.Ref.Extension == ".jpg");
        var (data, ext) = EmbeddedImageExtractor.Extract(doc, jpg.Ref);
        Assert.Equal(0xFF, data[0]);
        using var bmp = SKBitmap.Decode(data);
        Assert.Equal(1200, bmp.Width); // original resolution, not a page render
        var outDir = Fixtures.Temp("extracted");
        var files = EmbeddedImageExtractor.ExportAll(doc, list, outDir, zip: false);
        Assert.Equal(2, files.Count);
    }

    private static string MakeScan()
    {
        var path = Fixtures.Temp("scan.pdf");
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        using var bmp = PageOcr.RenderToBitmap(doc, 0, 200 / 72.0, default);
        using var rotated = OcrPreprocess.Rotate(bmp, 1.5); // a slightly crooked scan
        var jpg = Editing.ImageEditor.Encode(rotated, SKEncodedImageFormat.Jpeg, 85);
        File.WriteAllBytes(Fixtures.Temp("scan.jpg"), jpg);
        ImagesToPdf.Convert(new[] { Fixtures.Temp("scan.jpg") }, path, new ImagesToPdfOptions { Paper = PaperSize.FitImage });
        return path;
    }

    [Fact]
    public async Task Ocr_scan_becomes_searchable_and_editable_word()
    {
        var engine = OcrEngines.Default();
        Assert.True(engine != null, "Tesseract must be installed for this test");
        var scan = MakeScan();
        using var doc = PdfDocument.Open(scan);
        Assert.False(SearchableLayer.PageHasText(doc, 0));
        var t0 = DateTime.UtcNow;
        var r = await PageOcr.RecognizePageAsync(doc, 0, engine!, "en");
        _out.WriteLine($"OCR {r.Words.Count} words in {(DateTime.UtcNow - t0).TotalSeconds:0.0}s, skew detected {r.SkewDegrees:0.00}°");
        Assert.InRange(Math.Abs(r.SkewDegrees), 1.0, 2.0);
        SearchableLayer.Apply(doc, new Dictionary<int, OcrPageResult> { [0] = r });
        var hits = doc.Search(0, "imaginative");
        Assert.NotEmpty(hits);
        var hit = hits[0].Rects[0];
        _out.WriteLine($"hit rect {hit}");
        doc.Save(Fixtures.Temp("scan_searchable.pdf"));
        Fixtures.RenderPng(doc, 0, "scan_searchable.png");
        doc.Undo.UndoLast();
        Assert.Empty(doc.Search(0, "imaginative"));

        foreach (var mode in new[] { WordLayoutMode.EditableFlow, WordLayoutMode.PreserveLayout })
        {
            var model = await PdfConverter.ToDocModelAsync(doc, new[] { 0 }, new WordConversionOptions { Mode = mode }, null,
                new Dictionary<int, OcrPageResult> { [0] = r });
            var path = Fixtures.Temp($"scan_{mode}.docx");
            DocxWriter.Write(model, path, mode);
            AssertValid(path);
            using var w = WordprocessingDocument.Open(path, false);
            var text = w.MainDocumentPart!.Document.Body!.InnerText;
            Assert.Contains("Mud Kitchen", text);
            Assert.Contains("imaginative", text);
            var headings = w.MainDocumentPart.Document.Body.Descendants<DocumentFormat.OpenXml.Wordprocessing.ParagraphStyleId>().Count(s => s.Val!.Value!.StartsWith("Heading"));
            _out.WriteLine($"{mode}: {text.Length} chars, {headings} headings");
            if (mode == WordLayoutMode.EditableFlow) Assert.True(headings >= 1);
        }
    }

    [Fact]
    public async Task Digital_pdf_to_word_excel_powerpoint_are_valid()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var all = Enumerable.Range(0, doc.PageCount).ToArray();
        await PdfConverter.ToWordAsync(doc, all, Fixtures.Temp("word_flow.docx"), new WordConversionOptions());
        AssertValid(Fixtures.Temp("word_flow.docx"));
        using (var w = WordprocessingDocument.Open(Fixtures.Temp("word_flow.docx"), false))
        {
            Assert.Equal(2, w.MainDocumentPart!.ImageParts.Count()); // photo + logo embedded
            Assert.Contains("Stick Den Building", w.MainDocumentPart.Document.Body!.InnerText);
        }
        await PdfConverter.ToExcelAsync(doc, all, Fixtures.Temp("word.xlsx"));
        AssertValid(Fixtures.Temp("word.xlsx"));
        await PdfConverter.ToPowerPointAsync(doc, all, Fixtures.Temp("word_pages.pptx"));
        AssertValid(Fixtures.Temp("word_pages.pptx"));
        await PdfConverter.ToTextAsync(doc, all, Fixtures.Temp("word.txt"));
        Assert.Contains("Mud Kitchen", File.ReadAllText(Fixtures.Temp("word.txt")));
    }

    [Fact]
    public void Markdown_to_docx_keeps_structure()
    {
        var md = "# Summary\n\nThis **document** covers *outdoor* play.\n\n## Key points\n- One\n- Two\n  - Nested\n1. First\n\n| Item | Count |\n|---|---|\n| Pots | 4 |\n| Cups | 12 |\n";
        var model = MarkdownToDoc.Convert(md, "Test");
        var path = Fixtures.Temp("md.docx");
        DocxWriter.Write(model, path);
        AssertValid(path);
        using var w = WordprocessingDocument.Open(path, false);
        Assert.Single(w.MainDocumentPart!.Document.Body!.Descendants<DocumentFormat.OpenXml.Wordprocessing.Table>());
        Assert.Contains("Nested", w.MainDocumentPart.Document.Body.InnerText);
    }

    [Fact]
    public void Pptx_writer_output_is_schema_valid_with_chart_table_notes_image()
    {
        var img = File.ReadAllBytes(Fixtures.Path("source/photo.jpg"));
        var s = new SlideScene { Notes = "Say hello.\nThen explain." };
        s.Elements.Add(new ShapeElement { X = 40, Y = 40, W = 600, H = 80, Text = new TextBody { Size = 40, Bold = true, Paragraphs = { TextParagraph.Of("Hello") } } });
        s.Elements.Add(new ShapeElement { Kind = ShapeKind.RoundRect, X = 40, Y = 140, W = 300, H = 120, Fill = new Fill { Color = Rgb.Parse("2563EB"), GradientTo = Rgb.Parse("7C3AED") }, Shadow = true,
            Text = new TextBody { Color = Rgb.White, Anchor = TextAnchor.Middle, Paragraphs = { new TextParagraph { Bullet = "•", Runs = { new Run("Point") } } } } });
        s.Elements.Add(new ImageElement { X = 600, Y = 140, W = 300, H = 300, Data = img, ContentType = "image/jpeg", Crop = ImageElement.CoverCrop(1200, 800, 300, 300), Shape = ImageShape.RoundRect });
        s.Elements.Add(new TableElement { X = 40, Y = 300, W = 400, H = 120, Rows = new() { new() { "A", "B" }, new() { "1", "2" } }, HeaderFill = Rgb.Parse("111827") });
        var s2 = new SlideScene();
        foreach (var k in new[] { ChartKind.Column, ChartKind.Bar, ChartKind.Line, ChartKind.Pie, ChartKind.Doughnut })
            s2.Elements.Add(new ChartElement { Kind = k, X = 10 + (int)k * 180, Y = 40, W = 170, H = 200, Categories = { "2023", "2024" }, Series = { new ChartSeries("Pupils", new() { 30, 42 }) }, Colors = { Rgb.Parse("2563EB"), Rgb.Parse("F59E0B") }, Title = k.ToString() });
        var path = Fixtures.Temp("scene.pptx");
        PptxWriter.Write(new[] { s, s2 }, path);
        AssertValid(path);
    }

    internal static void AssertValid(string path)
    {
        using OpenXmlPackage pkg = Path.GetExtension(path) switch
        {
            ".docx" => WordprocessingDocument.Open(path, false),
            ".xlsx" => SpreadsheetDocument.Open(path, false),
            _ => PresentationDocument.Open(path, false),
        };
        var errors = new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2016).Validate(pkg).Take(10).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}")));
    }
}
