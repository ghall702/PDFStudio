using System.Text;
using System.Text.RegularExpressions;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Conversion;

/// <summary>A word on a page in points, top-left origin.</summary>
public sealed record LayoutWord(string Text, float X, float Y, float Width, float Height, float Size, bool Bold = false, bool Italic = false, string? Font = null)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float CenterY => Y + Height / 2;
}

public sealed class PageGraphics
{
    public List<RectF> Bullets { get; } = new();
    public List<RectF> Rulings { get; } = new();
}

internal sealed class LayoutLine
{
    public List<LayoutWord> Words { get; } = new();
    public float X => Words.Min(w => w.X);
    public float Right => Words.Max(w => w.Right);
    public float Y => Words.Min(w => w.Y);
    public float Bottom => Words.Max(w => w.Bottom);
    public float Size => Median(Words.Select(w => w.Size));
    public bool Bold => Words.Count(w => w.Bold) * 2 > Words.Count;
    public string Text => string.Join(" ", Words.Select(w => w.Text));
    public static float Median(IEnumerable<float> v) { var a = v.OrderBy(x => x).ToArray(); return a.Length == 0 ? 0 : a[a.Length / 2]; }
}

public enum WordLayoutMode { EditableFlow, PreserveLayout }

/// <summary>
/// Reconstructs document structure from positioned words (from the PDF text layer or OCR): columns, lines,
/// paragraphs, headings, lists and tables, keeping positions for preserve-layout output.
/// </summary>
public static partial class LayoutAnalyzer
{
    public static DocSection Analyze(IReadOnlyList<LayoutWord> words, float pageW, float pageH, WordLayoutMode mode, float bodySizeHint = 0, PageGraphics? graphics = null)
    {
        var sec = new DocSection { WidthPt = pageW, HeightPt = pageH };
        if (words.Count == 0) return sec;
        // Bordered tables (ruling lines) are taken out of the flow first; their words go into cells.
        var gridTables = new List<TableBlock>();
        if (graphics != null && graphics.Rulings.Count >= 4)
        {
            var remaining = words.ToList();
            foreach (var grid in Grids(graphics.Rulings))
            {
                var inside = remaining.Where(w => w.X + w.Width / 2 > grid.Left && w.X + w.Width / 2 < grid.Right && w.CenterY > grid.Top && w.CenterY < grid.Bottom).ToList();
                if (inside.Count == 0) continue;
                var t = new TableBlock { Position = new Placement(grid.Left, grid.Top, grid.Right - grid.Left, grid.Bottom - grid.Top) };
                for (int r = 0; r < grid.Rows.Count - 1; r++)
                {
                    var row = new List<string>();
                    for (int c = 0; c < grid.Cols.Count - 1; c++)
                    {
                        var cellWords = inside.Where(w => w.CenterY > grid.Rows[r] && w.CenterY < grid.Rows[r + 1] && w.X + w.Width / 2 > grid.Cols[c] && w.X + w.Width / 2 < grid.Cols[c + 1]).ToList();
                        row.Add(cellWords.Count == 0 ? "" : JoinLines(BuildLines(cellWords).OrderBy(l => l.Y).ToList()));
                    }
                    if (row.Any(x => x.Length > 0)) t.Rows.Add(row);
                }
                if (t.Rows.Count == 0) continue;
                gridTables.Add(t);
                remaining = remaining.Except(inside).ToList();
            }
            words = remaining;
        }
        if (graphics != null && graphics.Bullets.Count > 0) words = words.Concat(BulletWords(words, graphics.Bullets)).ToList();
        if (words.Count == 0) { sec.Blocks.AddRange(gridTables); return sec; }
        var lines = BuildLines(words);
        float body = bodySizeHint > 0 ? bodySizeHint : BodySize(lines);
        // Column split: process each column top-to-bottom (left column first).
        foreach (var column in SplitColumns(lines, pageW))
        {
            var ordered = column.OrderBy(l => l.Y).ToList();
            int i = 0;
            while (i < ordered.Count)
            {
                if (TryTable(ordered, i, out var table, out int consumed))
                {
                    sec.Blocks.Add(table);
                    i += consumed;
                    continue;
                }
                var para = new List<LayoutLine> { ordered[i] };
                int j = i + 1;
                while (j < ordered.Count && ContinuesParagraph(para[^1], ordered[j], para, body)) para.Add(ordered[j++]);
                sec.Blocks.Add(MakeParagraph(para, body, mode));
                i = j;
            }
        }
        if (gridTables.Count > 0)
        {
            // Put each table where it sits vertically among the other blocks.
            foreach (var t in gridTables)
            {
                int at = sec.Blocks.FindIndex(b => b.Position != null && b.Position.Y > t.Position!.Y);
                if (at < 0) sec.Blocks.Add(t); else sec.Blocks.Insert(at, t);
            }
        }
        return sec;
    }

    /// <summary>A bullet mark becomes a “•” word just left of the line it belongs to.</summary>
    private static IEnumerable<LayoutWord> BulletWords(IReadOnlyList<LayoutWord> words, IReadOnlyList<RectF> bullets)
    {
        foreach (var b in bullets)
        {
            float cy = (b.Bottom + b.Top) / 2; // already top-left origin: Bottom < Top in this list
            var next = words.Where(w => w.X > b.Right && w.X - b.Right < 30 && Math.Abs(w.CenterY - cy) < w.Height * 0.6f).OrderBy(w => w.X).FirstOrDefault();
            if (next == null) continue;
            yield return new LayoutWord("•", b.Left, next.Y, Math.Max(1, b.Right - b.Left), next.Height, next.Size);
        }
    }

    private sealed record Grid(float Left, float Top, float Right, float Bottom, List<float> Rows, List<float> Cols);

    /// <summary>Finds ruled grids: clusters of horizontal and vertical rulings that cross each other.</summary>
    private static List<Grid> Grids(IReadOnlyList<RectF> rulings)
    {
        static List<float> Distinct(IEnumerable<float> v, float tol = 2.5f)
            => v.OrderBy(x => x).Aggregate(new List<float>(), (acc, x) => { if (acc.Count == 0 || x - acc[^1] > tol) acc.Add(x); return acc; });
        // In this list Left/Right = x range and Bottom/Top = y range in top-left coordinates (Bottom = smaller y).
        var hs = rulings.Where(r => r.Right - r.Left > 8 && r.Top - r.Bottom < 3).ToList();
        var vs = rulings.Where(r => r.Top - r.Bottom > 6 && r.Right - r.Left < 3).ToList();
        var grids = new List<Grid>();
        var used = new HashSet<RectF>();
        foreach (var seed in vs)
        {
            if (used.Contains(seed)) continue;
            // Grow a cluster of verticals overlapping vertically (same table body).
            var cluster = new List<RectF> { seed };
            bool grew = true;
            while (grew)
            {
                grew = false;
                float top = cluster.Min(r => r.Bottom), bottom = cluster.Max(r => r.Top);
                foreach (var v in vs.Where(v => !cluster.Contains(v) && v.Bottom < bottom + 2 && v.Top > top - 2)) { cluster.Add(v); grew = true; }
            }
            foreach (var c in cluster) used.Add(c);
            float gTop = cluster.Min(r => r.Bottom), gBottom = cluster.Max(r => r.Top);
            var cols = Distinct(cluster.Select(r => (r.Left + r.Right) / 2));
            if (cols.Count < 2) continue;
            float gLeft = cols[0], gRight = cols[^1];
            var rows = Distinct(hs.Where(h => (h.Bottom + h.Top) / 2 > gTop - 2 && (h.Bottom + h.Top) / 2 < gBottom + 2 && h.Left < gLeft + 4 && h.Right > gRight - 4 || 
                                               (h.Bottom + h.Top) / 2 > gTop - 2 && (h.Bottom + h.Top) / 2 < gBottom + 2 && h.Left >= gLeft - 4 && h.Right <= gRight + 4)
                                  .Select(h => (h.Bottom + h.Top) / 2).Append(gTop).Append(gBottom));
            if (rows.Count < 3) continue; // at least two rows
            grids.Add(new Grid(gLeft, rows[0], gRight, rows[^1], rows, cols));
        }
        return grids;
    }

    internal static List<LayoutLine> BuildLines(IReadOnlyList<LayoutWord> words)
    {
        var sorted = words.OrderBy(w => w.CenterY).ThenBy(w => w.X).ToList();
        var lines = new List<LayoutLine>();
        foreach (var w in sorted)
        {
            LayoutLine? target = null;
            for (int k = lines.Count - 1; k >= 0 && k >= lines.Count - 4; k--)
            {
                var l = lines[k];
                float overlap = Math.Min(l.Bottom, w.Bottom) - Math.Max(l.Y, w.Y);
                if (overlap > Math.Min(l.Bottom - l.Y, w.Height) * 0.5f) { target = l; break; }
            }
            if (target == null) { target = new LayoutLine(); lines.Add(target); }
            target.Words.Add(w);
        }
        // Split lines at wide gaps (columns / table cells), keeping each piece a line.
        var result = new List<LayoutLine>();
        foreach (var l in lines)
        {
            l.Words.Sort((a, b) => a.X.CompareTo(b.X));
            var cur = new LayoutLine();
            foreach (var w in l.Words)
            {
                if (cur.Words.Count > 0 && w.X - cur.Words[^1].Right > Math.Max(w.Size, cur.Words[^1].Size) * 2.2f) { result.Add(cur); cur = new LayoutLine(); }
                cur.Words.Add(w);
            }
            if (cur.Words.Count > 0) result.Add(cur);
        }
        return result;
    }

    private static float BodySize(List<LayoutLine> lines)
    {
        // Size carrying the most characters.
        return lines.SelectMany(l => l.Words).GroupBy(w => MathF.Round(w.Size * 2) / 2).OrderByDescending(g => g.Sum(w => w.Text.Length)).First().Key;
    }

    private static IEnumerable<List<LayoutLine>> SplitColumns(List<LayoutLine> lines, float pageW)
    {
        // Look for an empty vertical band near the middle that most lines don't cross.
        float mid = pageW / 2;
        for (float band = mid - pageW * 0.12f; band <= mid + pageW * 0.12f; band += 4)
        {
            int crossing = lines.Count(l => l.X < band - 4 && l.Right > band + 4);
            int left = lines.Count(l => l.Right <= band), right = lines.Count(l => l.X >= band);
            if (crossing <= lines.Count * 0.08 && left >= 5 && right >= 5)
            {
                var full = lines.Where(l => l.X < band - 4 && l.Right > band + 4).ToList();
                var cols = new List<List<LayoutLine>>();
                // Full-width lines (titles) above the columns go first.
                float colTop = lines.Where(l => l.Right <= band || l.X >= band).Min(l => l.Y);
                var top = full.Where(l => l.Y < colTop).ToList();
                if (top.Count > 0) cols.Add(top);
                cols.Add(lines.Where(l => l.Right <= band).ToList());
                cols.Add(lines.Where(l => l.X >= band).ToList());
                var rest = full.Except(top).ToList();
                if (rest.Count > 0) cols.Add(rest);
                return cols;
            }
        }
        return new[] { lines };
    }

    private static bool ContinuesParagraph(LayoutLine prev, LayoutLine next, List<LayoutLine> para, float body)
    {
        float gap = next.Y - prev.Bottom;
        float h = Math.Max(prev.Bottom - prev.Y, 1);
        if (Math.Abs(next.Size - prev.Size) > prev.Size * 0.15f) return false;
        if (gap > h * 0.9f || gap < -h * 0.5f) return false;
        if (IsListStart(next.Text)) return false;
        if (prev.Bold != next.Bold && (prev.Size > body * 1.1f || next.Bold)) return false;
        if (next.X > prev.X + prev.Size * 3 && para.Count == 1) return false;
        // A short previous line that ends a sentence usually ends the paragraph.
        float width = para.Max(l => l.Right) - para.Min(l => l.X);
        if (para.Count > 1 && prev.Right < para.Min(l => l.X) + width * 0.7f && Regex.IsMatch(prev.Text, @"[.!?:]$")) return false;
        return true;
    }

    private static bool IsListStart(string t) => ListRx().IsMatch(t);

    private static ParagraphBlock MakeParagraph(List<LayoutLine> lines, float body, WordLayoutMode mode)
    {
        var p = new ParagraphBlock();
        float size = LayoutLine.Median(lines.Select(l => l.Size));
        bool bold = lines.All(l => l.Bold);
        string text = JoinLines(lines);
        var m = ListRx().Match(text);
        if (m.Success && text.Length > m.Length)
        {
            p.ListLevel = 0;
            p.Numbered = char.IsDigit(m.Groups[1].Value[0]) || char.IsLetter(m.Groups[1].Value[0]);
            text = text[m.Length..];
        }
        int words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (p.ListLevel < 0 && words <= 18 && lines.Count <= 3)
        {
            if (size >= body * 1.7f) p.HeadingLevel = 1;
            else if (size >= body * 1.35f) p.HeadingLevel = 2;
            else if (size >= body * 1.12f || bold && words <= 10 && !text.EndsWith('.')) p.HeadingLevel = 3;
        }
        // Spans: group runs of words with the same bold/italic.
        var allWords = lines.SelectMany(l => l.Words).ToList();
        var font = allWords.GroupBy(w => w.Font).OrderByDescending(g => g.Count()).First().Key;
        if (mode == WordLayoutMode.PreserveLayout || p.HeadingLevel == 0)
        {
            var sb = new StringBuilder();
            bool? b = null, it = null;
            void Flush() { if (sb.Length > 0) { p.Spans.Add(new TextSpan(sb.ToString(), b ?? false, it ?? false, mode == WordLayoutMode.PreserveLayout ? size : (Math.Abs(size - body) > 0.6f && p.HeadingLevel == 0 ? size : null), mode == WordLayoutMode.PreserveLayout ? CleanFont(font) : null)); sb.Clear(); } }
            var tokens = text.Split(' ');
            int wi = allWords.Count - tokens.Length;
            for (int k = 0; k < tokens.Length; k++)
            {
                var w = allWords[Math.Clamp(wi + k, 0, allWords.Count - 1)];
                if (b != null && (w.Bold != b || w.Italic != it)) Flush();
                b = w.Bold; it = w.Italic;
                if (sb.Length > 0 || p.Spans.Count > 0) sb.Append(' ');
                sb.Append(tokens[k]);
            }
            Flush();
        }
        else p.Spans.Add(new TextSpan(text));
        float x = lines.Min(l => l.X), y = lines.Min(l => l.Y), r = lines.Max(l => l.Right), bt = lines.Max(l => l.Bottom);
        p.Position = new Placement(x, y, r - x, bt - y);
        if (lines.Count > 1)
        {
            float lw = r - x;
            if (lines.All(l => Math.Abs((l.X + l.Right) / 2 - (x + r) / 2) < size) && lines.Any(l => l.X - x > size)) p.Alignment = "center";
        }
        else if (Math.Abs((x + r) / 2 - x - (r - x) / 2) < 1 && x > size * 6 && p.HeadingLevel > 0) p.Alignment = "left";
        return p;
    }

    private static string? CleanFont(string? f)
    {
        if (string.IsNullOrEmpty(f)) return null;
        var (family, _, _) = FontResolver.ParsePdfFontName(f);
        return family.Length > 0 ? family : null;
    }

    private static string JoinLines(List<LayoutLine> lines)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            var t = l.Text;
            if (sb.Length > 0)
            {
                if (sb[^1] == '-' && sb.Length > 1 && char.IsLetter(sb[^2]) && t.Length > 0 && char.IsLower(t[0])) sb.Length--; // de-hyphenate
                else sb.Append(' ');
            }
            sb.Append(t);
        }
        return sb.ToString();
    }

    /// <summary>≥3 consecutive rows with ≥2 cells whose left edges align ⇒ table.</summary>
    private static bool TryTable(List<LayoutLine> lines, int start, out TableBlock table, out int consumed)
    {
        table = null!; consumed = 0;
        // Gather rows: lines sharing the same vertical band form a row.
        var rows = new List<List<LayoutLine>>();
        int i = start;
        while (i < lines.Count)
        {
            var row = new List<LayoutLine> { lines[i] };
            int j = i + 1;
            while (j < lines.Count && Math.Abs(lines[j].Y - lines[i].Y) < (lines[i].Bottom - lines[i].Y) * 0.6f) row.Add(lines[j++]);
            if (row.Count < 2) break;
            rows.Add(row.OrderBy(l => l.X).ToList());
            i = j;
        }
        if (rows.Count < 3) return false;
        // Column anchors from the first row; most rows must align with them.
        var anchors = rows.SelectMany(r => r.Select(c => c.X)).OrderBy(x => x).Aggregate(new List<float>(), (acc, x) => { if (acc.Count == 0 || x - acc[^1] > 18) acc.Add(x); return acc; });
        if (anchors.Count < 2 || anchors.Count > 12) return false;
        int aligned = rows.Count(r => r.All(c => anchors.Any(a => Math.Abs(a - c.X) < 18)));
        if (aligned < rows.Count * 0.8) return false;
        table = new TableBlock();
        foreach (var r in rows)
        {
            var cells = Enumerable.Repeat("", anchors.Count).ToList();
            foreach (var c in r)
            {
                int col = anchors.Select((a, k) => (d: Math.Abs(a - c.X), k)).OrderBy(t => t.d).First().k;
                cells[col] = (cells[col].Length > 0 ? cells[col] + " " : "") + c.Text;
            }
            table.Rows.Add(cells);
        }
        float x = rows.SelectMany(r => r).Min(l => l.X), y = rows[0].Min(l => l.Y), rr = rows.SelectMany(r => r).Max(l => l.Right), b = rows[^1].Max(l => l.Bottom);
        table.Position = new Placement(x, y, rr - x, b - y);
        consumed = rows.Sum(r => r.Count);
        return true;
    }

    [GeneratedRegex(@"^([•●▪◦·○■□➢►✓\-–\*\uF000-\uF0FF]|\d{1,3}[.)]|[a-z][.)])\s+")] private static partial Regex ListRx();

    // ------------------------------------------------------------------ word sources

    /// <summary>Words from a page's text layer (points, top-left origin) with size and weight.</summary>
    public static unsafe List<LayoutWord> WordsFromTextLayer(PdfDocument doc, int pageIndex)
        => doc.WithTextPage(pageIndex, (page, tp) =>
        {
            float pageH = FPDF_GetPageHeightF(page);
            int n = FPDFText_CountChars(tp);
            var words = new List<LayoutWord>();
            var sb = new StringBuilder();
            float l = 0, t = 0, r = 0, b = 0, size = 0; bool bold = false, italic = false; string? font = null;
            var fontBuf = new byte[128];
            void Flush()
            {
                if (sb.Length > 0 && sb.ToString().Trim().Length > 0)
                    words.Add(new LayoutWord(sb.ToString().Trim(), l, pageH - t, r - l, t - b, size, bold, italic, font));
                sb.Clear();
            }
            for (int i = 0; i < n; i++)
            {
                uint u = FPDFText_GetUnicode(tp, i);
                char c = (char)u;
                double cl, cr, cb, ct;
                bool hasBox = FPDFText_GetCharBox(tp, i, &cl, &cr, &cb, &ct) != 0 && cr > cl;
                if (c is ' ' or '\r' or '\n' or '\t' || u == 0) { Flush(); continue; }
                float fs = (float)FPDFText_GetFontSize(tp, i);
                if (sb.Length > 0 && hasBox && (cl - r > Math.Max(fs, size) * 0.25 || Math.Abs(ct - t) > size * 0.6)) Flush();
                if (sb.Length == 0)
                {
                    l = (float)cl; r = (float)cr; b = (float)cb; t = (float)ct; size = fs;
                    int flags;
                    ulong len;
                    fixed (byte* p = fontBuf) len = FPDFText_GetFontInfo(tp, i, p, new CULong((nuint)fontBuf.Length), &flags).Value;
                    font = len > 1 ? Encoding.UTF8.GetString(fontBuf, 0, (int)Math.Min(len, (ulong)fontBuf.Length) - 1) : null;
                    int weight = FPDFText_GetFontWeight(tp, i);
                    bold = weight >= 600 || (font?.Contains("Bold", StringComparison.OrdinalIgnoreCase) ?? false);
                    italic = (flags & 0x40) != 0 || (font?.Contains("Italic", StringComparison.OrdinalIgnoreCase) ?? false);
                }
                else if (hasBox) { l = Math.Min(l, (float)cl); r = Math.Max(r, (float)cr); b = Math.Min(b, (float)cb); t = Math.Max(t, (float)ct); }
                sb.Append(c);
            }
            Flush();
            // Normalise heights: use font size for line grouping stability.
            return words.Select(w => w with { Y = w.Y - Math.Max(0, w.Size * 0.85f - w.Height) * 0.5f, Height = Math.Max(w.Height, w.Size * 0.85f) }).ToList();
        }, GatePriority.Background);

    /// <summary>
    /// Vector marks that carry structure: small filled shapes (list bullets) and thin lines/rectangles (table rulings).
    /// Returned in top-left page coordinates (RectF.Bottom = top edge, RectF.Top = bottom edge).
    /// </summary>
    public static unsafe PageGraphics GraphicsFromPage(PdfDocument doc, int pageIndex)
        => doc.WithPage(pageIndex, page =>
        {
            float pageH = FPDF_GetPageHeightF(page);
            var g = new PageGraphics();
            int n = FPDFPage_CountObjects(page);
            for (int k = 0; k < n && k < 20000; k++)
            {
                var obj = FPDFPage_GetObject(page, k);
                if (FPDFPageObj_GetType(obj) != PageObjPath) continue;
                float l, b, r, t;
                if (FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) == 0) continue;
                float w = r - l, h = t - b;
                int fill, stroke;
                FPDFPath_GetDrawMode(obj, &fill, &stroke);
                var rect = new RectF(l, pageH - t, r, pageH - b);
                if (fill != 0 && w is >= 1.5f and <= 9 && h is >= 1.5f and <= 9 && Math.Abs(w - h) < 2.5f) g.Bullets.Add(rect);
                else if (w < 3 && h > 6 || h < 3 && w > 8) g.Rulings.Add(rect);
                else if (stroke != 0 && FPDFPath_CountSegments(obj) is >= 4 and <= 6 && w > 8 && h > 6)
                {
                    // A stroked rectangle contributes its four edges.
                    g.Rulings.Add(new RectF(l, pageH - t, r, pageH - t + 0.5f));
                    g.Rulings.Add(new RectF(l, pageH - b - 0.5f, r, pageH - b));
                    g.Rulings.Add(new RectF(l, pageH - t, l + 0.5f, pageH - b));
                    g.Rulings.Add(new RectF(r - 0.5f, pageH - t, r, pageH - b));
                }
            }
            return g;
        }, GatePriority.Background);

    /// <summary>Words from OCR (pixels → points).</summary>
    public static List<LayoutWord> WordsFromOcr(OcrPageResult r)
    {
        double s = r.Scale <= 0 ? 1 : r.Scale;
        // Box height relative to font size depends on the letters: descenders ≈ 0.95, caps/ascenders ≈ 0.72, x-height ≈ 0.5.
        static double Ratio(string t) => t.Any(c => "gjpqy,;()[]{}".Contains(c)) ? 0.95 : t.Any(c => char.IsUpper(c) || char.IsDigit(c) || "bdfhklt'\"!?/".Contains(c)) ? 0.72 : 0.5;
        return r.Words.Select(w => new LayoutWord(w.Text, (float)(w.X / s), (float)(w.Y / s), (float)(w.Width / s), (float)(w.Height / s),
            (float)Math.Round(w.Height / s / Ratio(w.Text) * 2) / 2)).ToList();
    }
}
