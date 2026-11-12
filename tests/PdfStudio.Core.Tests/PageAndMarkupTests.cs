using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Rendering;
using PdfStudio.Core.Tools;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

public class PageAndMarkupTests
{
    private readonly ITestOutputHelper _out;
    public PageAndMarkupTests(ITestOutputHelper o) => _out = o;

    private static string Heading(PdfDocument d, int i) => Fixtures.Squash(d.GetPageText(i)).Trim().Split(' ').Take(2).Aggregate((a, b) => a + " " + b);

    [Fact]
    public void Move_insert_between_pages_delete_rotate_with_undo_redo()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        var keys = doc.Pages.Select(p => p.Key).ToArray();
        doc.MovePages(new[] { 2 }, 0); // page 3 to the front
        Assert.Equal("Page 3", Heading(doc, 0));
        Assert.Equal(keys[2], doc.GetPage(0).Key); // identity survives reordering

        // Drag another PDF (2 pages) between pages 1 and 2 → 5 pages.
        int n = doc.InsertFile(Fixtures.Path("word_export.pdf"), 1);
        Assert.Equal(2, n);
        Assert.Equal(5, doc.PageCount);
        Assert.Contains("Mud Kitchen", doc.GetPageText(1));

        doc.DeletePages(new[] { 4 });
        Assert.Equal(4, doc.PageCount);
        doc.RotatePages(new[] { 0 }, 1);
        Assert.True(doc.GetPage(0).Width > doc.GetPage(0).Height);

        // Undo everything, in reverse.
        doc.Undo.UndoLast(); Assert.True(doc.GetPage(0).Width < doc.GetPage(0).Height);
        doc.Undo.UndoLast(); Assert.Equal(5, doc.PageCount);
        doc.Undo.UndoLast(); Assert.Equal(3, doc.PageCount);
        doc.Undo.UndoLast(); Assert.Equal("Page 1", Heading(doc, 0));
        Assert.False(doc.IsDirty);
        doc.Undo.RedoLast(); doc.Undo.RedoLast();
        Assert.Equal(5, doc.PageCount);

        var path = Fixtures.Temp("reordered.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        Assert.Equal(5, re.PageCount);
        Assert.Equal("Page 3", Heading(re, 0));
    }

    [Fact]
    public void Duplicate_reverse_extract_and_blank()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        doc.DuplicatePages(new[] { 0 });
        Assert.Equal(4, doc.PageCount);
        Assert.Equal("Page 1", Heading(doc, 1));
        doc.ReversePages();
        Assert.Equal("Page 3", Heading(doc, 0));
        doc.InsertBlankPage(0, 595, 842);
        Assert.Equal(5, doc.PageCount);
        doc.ExtractPages(new[] { 1, 2 }, Fixtures.Temp("extract.pdf"));
        using var ex = PdfDocument.Open(Fixtures.Temp("extract.pdf"));
        Assert.Equal(2, ex.PageCount);
    }

    [Fact]
    public void Redaction_removes_text_and_image_pixels_permanently()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var hit = doc.Search(0, "imaginative").Single();
        var photo = ImageEditor.GetImages(doc, 0).OrderByDescending(i => i.Bounds.Width).First();
        var areas = new List<RectF> { hit.Rects[0].Inflate(1), new RectF(photo.Bounds.Left, photo.Bounds.Bottom, photo.Bounds.Left + 100, photo.Bounds.Bottom + 100) };
        var r = Redactor.Redact(doc, 0, areas);
        _out.WriteLine(r.ToString());
        Assert.True(r.Verified, r.Warning);
        var path = Fixtures.Temp("redacted.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        var text = Fixtures.Squash(re.GetPageText(0));
        Assert.DoesNotContain("imaginative", text);
        Assert.Contains("role play", text); // the rest of the sentence survives
        Fixtures.RenderPng(re, 0, "redacted.png");
        // The photo's pixels under the box are black in the stored image itself.
        var img = ImageEditor.GetImages(re, 0).OrderByDescending(i => i.Bounds.Width).First();
        var (bytes, _) = ImageEditor.Export(re, 0, img);
        using var bmp = SkiaSharp.SKBitmap.Decode(bytes);
        var px = bmp.GetPixel(10, bmp.Height - 10); // bottom-left corner of the image = redacted area
        Assert.True(px.Red < 30 && px.Green < 30 && px.Blue < 30, px.ToString());
    }

    [Fact]
    public void Annotations_highlight_ink_note_link_stamp_roundtrip()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        var hit = doc.Search(0, "quick brown fox").Single();
        AnnotationEditor.AddMarkup(doc, 0, MarkupKind.Highlight, hit.Rects, (255, 214, 10));
        AnnotationEditor.AddInk(doc, 0, new[] { new[] { (100f, 100f), (150f, 140f), (200f, 100f) } }, (220, 38, 38), 2);
        AnnotationEditor.AddNote(doc, 0, 400, 700, "Check this");
        AnnotationEditor.AddLink(doc, 0, new RectF(72, 300, 200, 320), "https://example.org");
        AnnotationEditor.AddImageStamp(doc, 0, new RectF(300, 200, 450, 260), File.ReadAllBytes(Fixtures.Path("source/logo.png")), "Approved");
        AnnotationEditor.AddRedline(doc, 0, doc.Search(0, "lazy dog").Single().Rects, "sleepy cat");
        var path = Fixtures.Temp("annotated.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        var list = AnnotationEditor.List(re, 0);
        foreach (var a in list) _out.WriteLine($"{a.Kind} {a.Contents}");
        Assert.Contains(list, a => a.Kind == "Highlight");
        Assert.Contains(list, a => a.Kind == "Drawing");
        Assert.Contains(list, a => a.Kind == "Note" && a.Contents == "Check this");
        Assert.Contains(list, a => a.Kind == "Stamp");
        Assert.Contains(list, a => a.Kind == "Strikethrough" && a.Contents.Contains("sleepy cat"));
        Assert.Contains(re.GetLinks(0), l => l.Uri == "https://example.org");
        Fixtures.RenderPng(re, 0, "annotated.png");
    }

    [Fact]
    public void Page_numbers_and_watermark_are_text()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        PageTools.AddPageNumbers(doc, Enumerable.Range(0, 3).ToList(), new PageNumberOptions { Format = "Page {n} of {N}" });
        PageTools.AddWatermark(doc, new[] { 0 }, new WatermarkOptions { Text = "DRAFT" });
        Assert.Contains("Page 2 of 3", doc.GetPageText(1));
        Assert.Contains("DRAFT", doc.GetPageText(0));
        Fixtures.RenderPng(doc, 0, "watermark.png");
    }

    [Fact]
    public void Merge_and_split()
    {
        PageTools.Merge(new[] { Fixtures.Path("reportlab.pdf"), Fixtures.Path("word_export.pdf") }, Fixtures.Temp("merged.pdf"));
        using var m = PdfDocument.Open(Fixtures.Temp("merged.pdf"));
        Assert.Equal(5, m.PageCount);
        var files = PageTools.Split(m, Fixtures.Temp("split"), PageTools.SplitMode.Ranges, ranges: "1-3; 4-");
        Assert.Equal(2, files.Count);
    }

    [Fact]
    public void Recycling_keeps_page_identity_and_rendering()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var key = doc.GetPage(1).Key;
        using (doc.RenderPage(0, 0.5)) { }
        using (doc.RenderPage(1, 0.5)) { }
        Assert.True(doc.MaybeRecycle(0));
        Assert.Equal(key, doc.GetPage(1).Key);
        Assert.True(Fixtures.InkRatio(doc, 0) > 0.01);
        TextEditor.AddText(doc, 0, 50, 50, "edit");
        Assert.False(doc.MaybeRecycle(0)); // unsaved edits: never recycled
    }

    [Fact]
    public void Ranges_compare_and_booklet()
    {
        Assert.Equal(new[] { 0, 1, 2, 4, 7, 8, 9 }, PageRange.Parse("1-3, 5, 8-", 10));
        Assert.Equal("1-3, 5, 8-10", PageRange.Format(new[] { 0, 1, 2, 4, 7, 8, 9 }));
        Assert.Throws<FormatException>(() => PageRange.Parse("0-2", 10));
        var sheets = PrintPlanner.Booklet(Enumerable.Range(0, 8).ToList());
        Assert.Equal(new[] { 7, 0 }, sheets[0].Pages);
        Assert.Equal(new[] { 1, 6 }, sheets[1].Pages);
        Assert.Equal(new[] { 5, 2 }, sheets[2].Pages);
        var diff = PdfCompare.DiffWords("the quick brown fox", "the slow brown fox jumps");
        Assert.Contains(diff, t => t.Kind == DiffKind.Deleted && t.Text == "quick");
        Assert.Contains(diff, t => t.Kind == DiffKind.Inserted && t.Text == "slow");
    }

    [Fact]
    public void Planner_uses_tiles_only_at_high_zoom_and_prefetches_ahead()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        var pages = doc.Pages;
        var fit = PageLayout.Build(pages, ViewMode.Continuous, PageLayout.FitWidthZoom(pages, 1500, ViewMode.Continuous), 1500);
        var plan = ViewportPlanner.Plan(doc, doc.Id, pages, fit, new RectD(0, 0, 1500, 800), 1.25, 0, 100);
        Assert.All(plan.Pages, p => Assert.True(p.Tiles.Single().Key.IsWholePage));
        Assert.Contains(plan.Requests, r => r.priority == RenderPriority.Prefetch);
        var zoomed = PageLayout.Build(pages, ViewMode.Continuous, 6, 1500);
        var plan2 = ViewportPlanner.Plan(doc, doc.Id, pages, zoomed, new RectD(1000, 1000, 1500, 800), 1.25, 0);
        Assert.True(plan2.Pages[0].Tiles.Count > 1);
        Assert.NotNull(plan2.Pages[0].Backing);
        // Quantised scales: small zoom changes map to the same render size.
        Assert.Equal(ViewportPlanner.QuantizeScale(1.32), ViewportPlanner.QuantizeScale(1.40));
        Assert.True(ViewportPlanner.QuantizeScale(1.32) >= 1.32 * 0.995); // never meaningfully below device resolution
    }
}

public class GeometryTests
{
    [Fact]
    public void Managed_mapping_matches_pdfium_for_all_rotations()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        for (int rot = 0; rot < 4; rot++)
        {
            if (rot > 0) doc.RotatePages(new[] { 0 }, 1);
            var g = doc.GetGeometry(0);
            Assert.Equal(rot, g.Rotation);
            Assert.Equal(doc.GetPage(0).Width, g.DisplayWidth, 1);
            foreach (var (dx, dy) in new[] { (10f, 20f), (300f, 100f), (50f, 700f) })
            {
                if (dx > g.DisplayWidth || dy > g.DisplayHeight) continue;
                var managed = g.ToPdf(dx, dy);
                var pdfium = doc.DisplayToPage(0, dx, dy);
                Assert.InRange(managed.x - pdfium.x, -0.5f, 0.5f);
                Assert.InRange(managed.y - pdfium.y, -0.5f, 0.5f);
                var back = g.ToDisplay(managed.x, managed.y);
                Assert.InRange(back.dx - dx, -0.01f, 0.01f);
            }
        }
    }
}
