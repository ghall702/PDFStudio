using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

/// <summary>
/// Phase-1 proof on documents made by real producers (LibreOffice export of a Word document; ReportLab):
/// select existing text → modify → save → reopen; select an embedded photo → replace/crop/export → save → reopen.
/// Before/after renders are written to TestOutput/ for visual inspection.
/// </summary>
public class EditingProofTests
{
    private readonly ITestOutputHelper _out;
    public EditingProofTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void Word_export_paragraph_edit_keeps_original_font_and_survives_reopen()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        Fixtures.RenderPng(doc, 0, "word_p1_before.png");
        var blocks = TextEditor.GetBlocks(doc, 0);
        foreach (var b in blocks) _out.WriteLine($"[{b.Lines.Count} lines, {b.FontSize:0.#}pt {b.First.BaseFontName}] {b.Text[..Math.Min(70, b.Text.Length)]}");
        var para = blocks.Single(b => b.Text.Contains("Children create their own meals"));
        Assert.True(para.Lines.Count >= 2, "paragraph should be grouped from several lines");

        // Only letters already present in the subset font: must keep the original embedded font.
        var newText = para.Text.Replace("\n", " ").Replace("messy", "messy and fun");
        var r = TextEditor.ReplaceText(doc, 0, para, newText);
        _out.WriteLine($"font: {r.Font.Description}; lines {r.LineCount}; warning {r.Warning}");
        Assert.True(r.Applied);
        Assert.True(r.Font.IsOriginalFont);

        var path = Fixtures.Temp("word_edited.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        var text = Fixtures.Squash(re.GetPageText(0));
        Assert.Contains("messy and fun", text);
        Assert.DoesNotContain("It is messy, imaginative", text);
        Assert.Contains("Mud Kitchen Cooking", text); // untouched content preserved
        Fixtures.RenderPng(re, 0, "word_p1_after_text.png");
        Assert.True(Fixtures.InkRatio(re, 0) > 0.01);
    }

    [Fact]
    public void Characters_missing_from_subset_font_fall_back_to_matching_installed_font()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var heading = TextEditor.GetBlocks(doc, 0).First(b => b.Text.Contains("Mud Kitchen"));
        var r = TextEditor.ReplaceText(doc, 0, heading, "Mud Kitchen Quiz — Zébra ½ ✓");
        _out.WriteLine($"{heading.First.BaseFontName} → {r.Font.Description} ({r.Warning})");
        Assert.True(r.Applied);
        Assert.NotNull(r.Warning); // ✓ is not in the subset: drawn with a fallback, everything else keeps the original font
        var path = Fixtures.Temp("word_fallback.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        Assert.Contains("Zébra ½", re.GetPageText(0));
        Fixtures.RenderPng(re, 0, "word_p1_after_fallback.png");
    }

    [Fact]
    public void Non_embedded_standard_font_text_edit_and_undo()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        var block = TextEditor.GetBlocks(doc, 0).First(b => b.Text.Contains("Attendance"));
        TextEditor.ReplaceText(doc, 0, block, "Attendance was recorded every Thursday.");
        Assert.Contains("Thursday", doc.GetPageText(0));
        Assert.True(doc.Undo.UndoLast());
        Assert.Contains("Wednesday", doc.GetPageText(0));
        Assert.True(doc.Undo.RedoLast());
        Assert.Contains("Thursday", doc.GetPageText(0));
    }

    [Fact]
    public void Embedded_photo_replace_keeps_jpeg_bytes_and_frame()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var images = ImageEditor.GetImages(doc, 0);
        foreach (var i in images) _out.WriteLine($"image #{i.ObjectIndex} {i.PixelWidth}x{i.PixelHeight} {i.Filter} {i.EffectiveDpi:0}dpi at {i.Bounds}");
        var photo = images.OrderByDescending(i => i.Bounds.Width * i.Bounds.Height).First();

        var (data, ext) = ImageEditor.Export(doc, 0, photo);
        Assert.True(data.Length > 1000);
        _out.WriteLine($"exported {ext} {data.Length} bytes");

        var replacement = File.ReadAllBytes(Fixtures.Path("source/replacement.jpg"));
        ImageEditor.Replace(doc, 0, photo, replacement);
        var path = Fixtures.Temp("word_image_replaced.pdf");
        doc.Save(path);

        using var re = PdfDocument.Open(path);
        var after = ImageEditor.GetImages(re, 0);
        var newImg = after.Single(i => i.PixelWidth == 300 && i.PixelHeight == 200);
        Assert.Equal("DCTDecode", newImg.Filter); // JPEG embedded as-is, not re-encoded
        var (bytes, e2) = ImageEditor.Export(re, 0, newImg);
        Assert.Equal(".jpg", e2);
        Assert.Equal(replacement, bytes);
        // Fitted inside the original frame without distortion (3:2 image).
        Assert.InRange(newImg.Bounds.Width / newImg.Bounds.Height, 1.49f, 1.51f);
        Assert.True(newImg.Bounds.Left >= photo.Bounds.Left - 0.5f && newImg.Bounds.Right <= photo.Bounds.Right + 0.5f);
        Fixtures.RenderPng(re, 0, "word_p1_after_image.png");
    }

    [Fact]
    public void Transparent_png_export_crop_rotate_delete_round_trip()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("word_export.pdf"));
        var logo = ImageEditor.GetImages(doc, 1).Single();
        var (png, ext) = ImageEditor.Export(doc, 1, logo);
        Assert.Equal(".png", ext);
        using (var bmp = SKBitmap.Decode(png))
        {
            Assert.Equal(0, bmp.GetPixel(2, 2).Alpha);                         // transparent corner preserved
            Assert.Equal(255, bmp.GetPixel(bmp.Width / 2, 50 * bmp.Height / 400).Alpha); // ring is opaque
        }
        ImageEditor.Crop(doc, 1, logo, 0, 0, 0.5f, 0.5f);
        var cropped = ImageEditor.GetImages(doc, 1).Single();
        Assert.InRange(cropped.Bounds.Width, logo.Bounds.Width * 0.45f, logo.Bounds.Width * 0.55f);
        // Top-left quarter stays at the top-left of the old frame.
        Assert.InRange(cropped.Bounds.Top, logo.Bounds.Top - 1, logo.Bounds.Top + 1);
        Assert.InRange(cropped.Bounds.Left, logo.Bounds.Left - 1, logo.Bounds.Left + 1);

        ImageEditor.Rotate(doc, 1, cropped, 1);
        var path = Fixtures.Temp("word_logo_cropped.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        Assert.Single(ImageEditor.GetImages(re, 1));
        Fixtures.RenderPng(re, 1, "word_p2_after_crop_rotate.png");

        ImageEditor.Delete(doc, 1, ImageEditor.GetImages(doc, 1).Single());
        Assert.Empty(ImageEditor.GetImages(doc, 1));
        doc.Undo.UndoLast();
        Assert.Single(ImageEditor.GetImages(doc, 1));
    }

    [Fact]
    public void Added_text_is_real_text()
    {
        using var doc = PdfDocument.Open(Fixtures.Path("reportlab.pdf"));
        TextEditor.AddText(doc, 2, 72, 300, "Signed off by the head teacher", "Arial", 14);
        var path = Fixtures.Temp("added.pdf");
        doc.Save(path);
        using var re = PdfDocument.Open(path);
        Assert.Contains("Signed off by the head teacher", re.GetPageText(2));
    }
}

/// <summary>Records, for each installed system font, whether text added with it can be extracted again (CI diagnostics).</summary>
public class FontRoundTripDiagnostics
{
    private readonly ITestOutputHelper _out;
    public FontRoundTripDiagnostics(ITestOutputHelper o) => _out = o;

    [Fact]
    public void System_font_text_round_trip_keeps_normal_spaces_in_every_installed_font()
    {
        foreach (var family in new[] { "Arial", "Segoe UI", "Calibri", "Times New Roman", "Segoe UI Symbol", "Liberation Sans", "DejaVu Sans", "Carlito" })
        {
            var face = FontResolver.Find(family, false, false);
            if (face == null || !face.Family.StartsWith(family.Split(' ')[0], StringComparison.OrdinalIgnoreCase)) { _out.WriteLine($"{family}: not installed"); continue; }
            using var doc = PdfStudio.Core.Tools.PageTools.CreateBlank(1, 595, 842);
            TextEditor.AddText(doc, 0, 72, 700, "Signed off Zébra ½", face.Family, 14);
            TextEditor.AddText(doc, 0, 72, 660, "Ωμέγα Привет ✓", face.Family, 14);
            var path = Fixtures.Temp($"font-rt-{face.Family.Replace(' ', '_')}.pdf");
            doc.Save(path);
            using var re = PdfDocument.Open(path);
            var text = re.GetPageText(0).Trim();
            using var ps = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
            var fonts = ps.Internals.GetAllObjects().OfType<PdfSharp.Pdf.PdfDictionary>().Where(d => d.Elements.GetName("/Type") == "/Font" && d.Elements.GetName("/Subtype") == "/Type0").ToList();
            string detail = string.Join("; ", fonts.Select(f =>
            {
                var tu = f.Elements.GetDictionary("/ToUnicode");
                var cmap = tu?.Stream != null ? System.Text.Encoding.ASCII.GetString(tu.Stream.UnfilteredValue) : "";
                int entries = System.Text.RegularExpressions.Regex.Matches(cmap, "<[0-9A-Fa-f]+>\\s*<[0-9A-Fa-f]+>").Count;
                return $"{f.Elements.GetName("/BaseFont")} ToUnicode={(tu != null ? $"{entries} entries" : "none")} Encoding={f.Elements.GetName("/Encoding")}";
            }));
            var line = $"{family} ({face.FilePath}): extracted “{text.Replace("\n", " / ")}” WinAnsi {(text.Contains("Signed off Zébra ½") ? "OK" : "MISMATCH")}, Unicode {(text.Contains("Ωμέγα") ? "OK" : "MISMATCH")} | {detail}";
            _out.WriteLine(line);
            Console.WriteLine("FONT-DIAG " + line);
            Assert.Contains("Signed off Zébra ½", text);
            // Only expect the Greek/Cyrillic line from fonts that actually contain those letters (Segoe UI Symbol doesn't).
            if (FontResolver.MissingGlyphs(face, "ΩμέγαПривет".ToList()) is { Count: 0 }) Assert.Contains("Ωμέγα Привет", text);
            Assert.DoesNotContain('\u00A0', text);
        }
    }
}
