using System.Text.RegularExpressions;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Tools;

public enum StampPosition { TopLeft, TopCenter, TopRight, BottomLeft, BottomCenter, BottomRight, Center }

public sealed record MergeInput(string Path, string? Pages = null, string? Password = null);

public sealed record PageNumberOptions
{
    /// <summary>{n} = page number, {N} = total.</summary>
    public string Format { get; init; } = "{n}";
    public StampPosition Position { get; init; } = StampPosition.BottomCenter;
    public int StartAt { get; init; } = 1;
    public float FontSize { get; init; } = 10;
    public string Font { get; init; } = "Helvetica";
    public float MarginPt { get; init; } = 28;
    public (byte R, byte G, byte B) Color { get; init; } = (60, 60, 60);
    public bool SkipFirstPage { get; init; }
    public NumberStyle Style { get; init; } = NumberStyle.Arabic;
    /// <summary>Pages (zero-based) that get no number.</summary>
    public IReadOnlySet<int> Excluded { get; init; } = new HashSet<int>();
    /// <summary>Whether excluded pages still advance the count (e.g. an unnumbered cover counted as page 1).</summary>
    public bool CountExcludedPages { get; init; } = true;
}

public enum NumberStyle { Arabic, RomanLower, RomanUpper, LetterLower, LetterUpper }

public sealed record WatermarkOptions
{
    public string? Text { get; init; } = "CONFIDENTIAL";
    public byte[]? Image { get; init; }
    public float FontSize { get; init; } = 60;
    public float Opacity { get; init; } = 0.15f;
    public float RotationDegrees { get; init; } = 45;
    public (byte R, byte G, byte B) Color { get; init; } = (200, 30, 30);
    public bool BehindContent { get; init; }
    public StampPosition Position { get; init; } = StampPosition.Center;
    public string Font { get; init; } = "Helvetica-Bold";
    public float MarginPt { get; init; } = 36;
    /// <summary>Image width as a fraction of the page width.</summary>
    public float ImageScale { get; init; } = 0.5f;
}

/// <summary>Page ranges ("1-3, 5, 8-") → zero-based indices.</summary>
public static partial class PageRange
{
    public static List<int> Parse(string text, int pageCount)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) return Enumerable.Range(0, pageCount).ToList();
        foreach (var part in text.Split(',', ';'))
        {
            var p = part.Trim().ToLowerInvariant();
            if (p.Length == 0) continue;
            if (p is "odd" or "even") { result.AddRange(Enumerable.Range(0, pageCount).Where(i => (i % 2 == 0) == (p == "odd"))); continue; }
            var m = RangeRx().Match(p);
            if (!m.Success) throw new FormatException($"“{part.Trim()}” isn't a page or range (e.g. 1-3, 5, 8-).");
            int a = m.Groups[1].Success && m.Groups[1].Value.Length > 0 ? int.Parse(m.Groups[1].Value) : 1;
            int b = m.Groups[2].Success ? (m.Groups[3].Value.Length > 0 ? int.Parse(m.Groups[3].Value) : pageCount) : a;
            if (a < 1 || b > pageCount || a > b) throw new FormatException($"Pages must be between 1 and {pageCount}.");
            for (int i = a; i <= b; i++) result.Add(i - 1);
        }
        return result.Distinct().ToList();
    }

    public static string Format(IEnumerable<int> indices)
    {
        var s = indices.Distinct().OrderBy(i => i).ToList();
        var parts = new List<string>();
        for (int i = 0; i < s.Count;)
        {
            int j = i;
            while (j + 1 < s.Count && s[j + 1] == s[j] + 1) j++;
            parts.Add(j > i ? $"{s[i] + 1}-{s[j] + 1}" : $"{s[i] + 1}");
            i = j + 1;
        }
        return string.Join(", ", parts);
    }

    [GeneratedRegex(@"^(\d*)\s*(-\s*(\d*))?$")] private static partial Regex RangeRx();
}

public static unsafe class PageTools
{
    private static (float x, float y) Anchor(StampPosition p, float w, float h, float tw, float th, float margin) => p switch
    {
        StampPosition.TopLeft => (margin, h - margin - th),
        StampPosition.TopCenter => ((w - tw) / 2, h - margin - th),
        StampPosition.TopRight => (w - margin - tw, h - margin - th),
        StampPosition.BottomLeft => (margin, margin),
        StampPosition.BottomRight => (w - margin - tw, margin),
        StampPosition.Center => ((w - tw) / 2, (h - th) / 2),
        _ => ((w - tw) / 2, margin),
    };

    /// <summary>Adds page numbers as real text (one undo step per page).</summary>
    public static void AddPageNumbers(PdfDocument doc, IReadOnlyList<int> pages, PageNumberOptions o)
    {
        int total = doc.PageCount;
        int n = o.StartAt - 1;
        var ordered = pages.OrderBy(p => p).ToList();
        int numberedTotal = o.CountExcludedPages ? ordered.Count : ordered.Count(p => !o.Excluded.Contains(p) && !(o.SkipFirstPage && p == 0));
        foreach (var p in ordered)
        {
            bool skip = o.Excluded.Contains(p) || (o.SkipFirstPage && p == 0);
            if (!skip || o.CountExcludedPages) n++;
            if (skip) continue;
            var label = o.Format.Replace("{n}", FormatNumber(n, o.Style)).Replace("{N}", FormatNumber(o.StartAt - 1 + numberedTotal, o.Style)).Replace("{T}", total.ToString());
            StampText(doc, p, label, o.Font, o.FontSize, o.Color, 1f, 0, o.Position, o.MarginPt, false, "Page Numbers");
        }
    }

    public static string FormatNumber(int n, NumberStyle style) => style switch
    {
        NumberStyle.RomanLower => Roman(n).ToLowerInvariant(),
        NumberStyle.RomanUpper => Roman(n),
        NumberStyle.LetterLower => Letters(n).ToLowerInvariant(),
        NumberStyle.LetterUpper => Letters(n),
        _ => n.ToString(),
    };

    private static string Roman(int n)
    {
        if (n <= 0 || n > 3999) return n.ToString();
        var map = new (int v, string s)[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") };
        var sb = new System.Text.StringBuilder();
        foreach (var (v, r) in map) while (n >= v) { sb.Append(r); n -= v; }
        return sb.ToString();
    }

    private static string Letters(int n)
    {
        if (n <= 0) return n.ToString();
        var s = ""; while (n > 0) { n--; s = (char)('A' + n % 26) + s; n /= 26; }
        return s;
    }

    public static void AddWatermark(PdfDocument doc, IReadOnlyList<int> pages, WatermarkOptions o)
    {
        foreach (var p in pages)
        {
            if (o.Image != null) StampImage(doc, p, o);
            else if (!string.IsNullOrEmpty(o.Text)) StampText(doc, p, o.Text!, o.Font, o.FontSize, o.Color, o.Opacity, o.RotationDegrees, o.Position, o.Position == StampPosition.Center ? 0 : o.MarginPt, o.BehindContent, "Watermark");
        }
    }

    private static void StampText(PdfDocument doc, int p, string text, string font, float size, (byte R, byte G, byte B) color, float opacity, float rotation,
        StampPosition pos, float margin, bool behind, string undo)
    {
        doc.EditPage(p, undo, page =>
        {
            IntPtr f;
            if (FontResolver.IsWinAnsi(text)) f = doc.GetOrLoadStandardFont(font.Contains('-') ? font : FontResolver.StandardFontName(FontResolver.LooksSerif(font), FontResolver.LooksMono(font), false, false));
            else
            {
                var face = FontResolver.Find(font, false, false) ?? FontResolver.FindSubstitute(font, false, false, false, false);
                f = face != null ? doc.GetOrLoadSystemFont(face) : doc.GetOrLoadStandardFont("Helvetica");
            }
            float tw = TextEditor.MeasureWidth(f, size, text), th = size * 0.72f;
            var (w, h, l, b, rot) = DisplayBox(page);
            var (ax, ay) = Anchor(pos, w, h, tw, th, margin);
            // Rotate about the text centre; then map display coordinates to the unrotated page.
            double a = rotation * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
            double cx = ax + tw / 2, cy = ay + th / 2;
            double ox = cx - (cos * tw / 2 - sin * th / 2), oy = cy - (sin * tw / 2 + cos * th / 2);
            int z = 0;
            foreach (var (piece, d) in TextEditor.Pieces(doc, f, size, text))
            {
                var obj = FPDFPageObj_CreateTextObj(doc.Handle, f, size);
                fixed (char* pt = piece + "\0") FPDFText_SetText(obj, pt);
                FPDFPageObj_SetFillColor(obj, color.R, color.G, color.B, (uint)(opacity * 255));
                ApplyDisplayMatrix(obj, cos, sin, -sin, cos, ox + cos * d, oy + sin * d, w, h, l, b, rot);
                if (behind) FPDFPage_InsertObjectAtIndex(page, obj, (nuint)z++); else FPDFPage_InsertObject(page, obj);
            }
            return true;
        });
    }

    private static void StampImage(PdfDocument doc, int p, WatermarkOptions o)
    {
        doc.EditPage(p, "Watermark", page =>
        {
            var obj = ImageEditor.CreateImageObject(doc, page, o.Image!, out int pw, out int ph);
            var (w, h, l, b, rot) = DisplayBox(page);
            float iw = w * o.ImageScale, ih = pw > 0 ? iw * ph / pw : iw;
            FPDFPageObj_SetFillColor(obj, 255, 255, 255, (uint)(o.Opacity * 255));
            double a = o.RotationDegrees * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
            // Centre of the image's rotated bounding box at the chosen position.
            double bw = Math.Abs(cos * iw) + Math.Abs(sin * ih), bh = Math.Abs(sin * iw) + Math.Abs(cos * ih);
            var (ax, ay) = o.Position == StampPosition.Center ? ((w - (float)bw) / 2, (h - (float)bh) / 2) : Anchor(o.Position, w, h, (float)bw, (float)bh, o.MarginPt);
            double cx = ax + bw / 2, cy = ay + bh / 2;
            double ox = cx - (cos * iw / 2 - sin * ih / 2), oy = cy - (sin * iw / 2 + cos * ih / 2);
            ApplyDisplayMatrix(obj, cos * iw, sin * iw, -sin * ih, cos * ih, ox, oy, w, h, l, b, rot);
            if (o.BehindContent) FPDFPage_InsertObjectAtIndex(page, obj, 0); else FPDFPage_InsertObject(page, obj);
            return true;
        });
    }

    /// <summary>Displayed page size and media-box origin/rotation.</summary>
    private static (float w, float h, float l, float b, int rot) DisplayBox(IntPtr page)
    {
        float l, b, r, t;
        if (FPDFPage_GetCropBox(page, &l, &b, &r, &t) == 0 && FPDFPage_GetMediaBox(page, &l, &b, &r, &t) == 0) { l = 0; b = 0; r = FPDF_GetPageWidthF(page); t = FPDF_GetPageHeightF(page); }
        int rot = FPDFPage_GetRotation(page);
        float w = r - l, h = t - b;
        return rot % 2 == 1 ? (h, w, l, b, rot) : (w, h, l, b, rot);
    }

    /// <summary>Sets an object matrix given in display space (y up, origin bottom-left of the visible page).</summary>
    private static void ApplyDisplayMatrix(IntPtr obj, double a, double b, double c, double d, double e, double f, float w, float h, float l, float bt, int rot)
    {
        // display → unrotated page: rotate back by the page rotation (clockwise /Rotate).
        double ra, rb, rc, rd, re, rf;
        switch (rot)
        {
            case 1: ra = 0; rb = 1; rc = -1; rd = 0; re = h; rf = 0; break;          // 90°
            case 2: ra = -1; rb = 0; rc = 0; rd = -1; re = w; rf = h; break;          // 180°
            case 3: ra = 0; rb = -1; rc = 1; rd = 0; re = 0; rf = w; break;           // 270°
            default: ra = 1; rb = 0; rc = 0; rd = 1; re = 0; rf = 0; break;
        }
        // M = Disp × R (row-vector convention, as PDF)
        double na = a * ra + b * rc, nb = a * rb + b * rd, nc = c * ra + d * rc, nd = c * rb + d * rd;
        double ne = e * ra + f * rc + re + l, nf = e * rb + f * rd + rf + bt;
        var m = new FsMatrix((float)na, (float)nb, (float)nc, (float)nd, (float)ne, (float)nf);
        FPDFPageObj_SetMatrix(obj, &m);
    }

    // ------------------------------------------------------------------ merge / split

    public static void Merge(IReadOnlyList<string> inputs, string output, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
        => Merge(inputs.Select(i => new MergeInput(i)).ToList(), output, progress, ct);

    /// <summary>Merges files in order; each input can contribute a page range ("1-3, 7") and carry its password.</summary>
    public static void Merge(IReadOnlyList<MergeInput> inputs, string output, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        using var result = PdfDocument.CreateNew(Path.GetFileNameWithoutExtension(output));
        for (int i = 0; i < inputs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var input = inputs[i];
            if (string.IsNullOrWhiteSpace(input.Pages)) result.InsertFile(input.Path, result.PageCount, input.Password);
            else
            {
                using var src = PdfDocument.Open(input.Path, input.Password);
                var pages = PageRange.Parse(input.Pages!, src.PageCount);
                if (pages.Count > 0) result.InsertPagesFrom(src, pages, result.PageCount, "Merge");
            }
            progress?.Report(new ExportProgress(i + 1, inputs.Count, System.IO.Path.GetFileName(input.Path)));
        }
        result.Undo.ClearHistory();
        result.Save(output, new SaveOptions { BecomeDocumentPath = false });
    }

    public enum SplitMode { EveryNPages, Ranges, MaxFileSize, ExtractToOneFile }

    /// <summary>Splits into several files. Ranges: "1-3; 4-10; 11-" (each becomes a file).</summary>
    public static IReadOnlyList<string> Split(PdfDocument doc, string outputFolder, SplitMode mode, int everyN = 1, string? ranges = null,
        long maxBytes = 10 << 20, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputFolder);
        var groups = new List<List<int>>();
        switch (mode)
        {
            case SplitMode.EveryNPages:
                for (int i = 0; i < doc.PageCount; i += Math.Max(1, everyN)) groups.Add(Enumerable.Range(i, Math.Min(everyN, doc.PageCount - i)).ToList());
                break;
            case SplitMode.Ranges:
                foreach (var r in (ranges ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)) { var g = PageRange.Parse(r, doc.PageCount); if (g.Count > 0) groups.Add(g); }
                break;
            case SplitMode.ExtractToOneFile:
                var all = PageRange.Parse((ranges ?? "").Replace(';', ','), doc.PageCount);
                if (all.Count > 0) groups.Add(all);
                break;
            case SplitMode.MaxFileSize:
                long avg = doc.FileSize / Math.Max(1, doc.PageCount);
                int per = (int)Math.Max(1, maxBytes / Math.Max(1, avg));
                for (int i = 0; i < doc.PageCount; i += per) groups.Add(Enumerable.Range(i, Math.Min(per, doc.PageCount - i)).ToList());
                break;
        }
        var files = new List<string>();
        for (int g = 0; g < groups.Count; g++)
        {
            ct.ThrowIfCancellationRequested();
            var name = PageImageExporter.Sanitize($"{doc.DisplayName} - pages {PageRange.Format(groups[g])}") + ".pdf";
            var path = PageImageExporter.UniquePath(Path.Combine(outputFolder, name));
            doc.ExtractPages(groups[g], path);
            files.Add(path);
            progress?.Report(new ExportProgress(g + 1, groups.Count, name));
        }
        return files;
    }

    public static PdfDocument CreateBlank(int pages, float widthPt, float heightPt)
    {
        var d = PdfDocument.CreateNew();
        for (int i = 0; i < pages; i++) d.InsertBlankPage(i, widthPt, heightPt);
        d.Undo.ClearHistory();
        return d;
    }
}
