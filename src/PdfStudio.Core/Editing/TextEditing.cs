using System.Text;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Editing;

public readonly record struct RectF(float Left, float Bottom, float Right, float Top)
{
    public float Width => Right - Left;
    public float Height => Top - Bottom;
    public bool Contains(float x, float y, float tol = 0) => x >= Left - tol && x <= Right + tol && y >= Bottom - tol && y <= Top + tol;
    public RectF Union(RectF o) => new(Math.Min(Left, o.Left), Math.Min(Bottom, o.Bottom), Math.Max(Right, o.Right), Math.Max(Top, o.Top));
    public bool Intersects(RectF o) => Left < o.Right && o.Left < Right && Bottom < o.Top && o.Bottom < Top;
    public RectF Inflate(float d) => new(Left - d, Bottom - d, Right + d, Top + d);
    public static RectF Empty => new(0, 0, 0, 0);
}

public enum TextAlign { Left, Center, Right, Justify }

/// <summary>One PDF text object.</summary>
public sealed class TextRun
{
    public int ObjectIndex { get; init; }
    public string Text { get; init; } = "";
    public RectF Bounds { get; init; }
    public FsMatrix Matrix { get; init; }
    public float RawFontSize { get; init; }
    /// <summary>Visual size in points (font size × text matrix scale).</summary>
    public float FontSize { get; init; }
    public IntPtr Font { get; init; }
    public string BaseFontName { get; init; } = "";
    public string FamilyName { get; init; } = "";
    public bool Embedded { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public uint R { get; init; }
    public uint G { get; init; }
    public uint B { get; init; }
    public uint A { get; init; } = 255;
    public int RenderMode { get; init; }
    public bool Horizontal => Math.Abs(Matrix.B) < 1e-3 && Math.Abs(Matrix.C) < 1e-3 && Matrix.A > 0 && Matrix.D > 0;
    public float BaselineY => Matrix.F;
    public float OriginX => Matrix.E;
}

public sealed class TextLineInfo
{
    public List<TextRun> Runs { get; } = new();
    public string Text { get; set; } = "";
    public float Baseline => Runs[0].BaselineY;
    public RectF Bounds => Runs.Select(r => r.Bounds).Aggregate((a, b) => a.Union(b));
}

/// <summary>A paragraph (or single line) of existing text, the unit the editor works with.</summary>
public sealed class TextBlock
{
    public List<TextLineInfo> Lines { get; } = new();
    public RectF Bounds => Lines.Select(l => l.Bounds).Aggregate((a, b) => a.Union(b));
    public string Text => string.Join("\n", Lines.Select(l => l.Text));
    /// <summary>The run that defines the block's style: the one carrying the most text (not a bullet glyph).</summary>
    public TextRun First => Runs.OrderByDescending(r => r.Text.Count(char.IsLetterOrDigit)).ThenBy(r => r.ObjectIndex).First();
    public float FontSize => First.FontSize;
    public float LineSpacing => Lines.Count > 1 ? (Lines[0].Baseline - Lines[^1].Baseline) / (Lines.Count - 1) : First.FontSize * 1.2f;
    public IEnumerable<TextRun> Runs => Lines.SelectMany(l => l.Runs);
    /// <summary>Object indices; with the page text, identifies the block again after the page is reloaded.</summary>
    public int[] ObjectIndices => Runs.Select(r => r.ObjectIndex).OrderBy(i => i).ToArray();
    public TextAlign GuessAlignment()
    {
        if (Lines.Count < 2) return TextAlign.Left;
        var b = Bounds;
        float leftVar = Lines.Max(l => Math.Abs(l.Bounds.Left - b.Left));
        float rightVar = Lines.Take(Lines.Count - 1).Max(l => Math.Abs(b.Right - l.Bounds.Right));
        float centerVar = Lines.Max(l => Math.Abs((l.Bounds.Left + l.Bounds.Right) / 2 - (b.Left + b.Right) / 2));
        if (leftVar < FontSize * 0.5f && rightVar < FontSize * 0.5f && Lines.Count > 2) return TextAlign.Justify;
        if (leftVar < FontSize * 0.5f) return TextAlign.Left;
        if (centerVar < FontSize * 0.5f) return TextAlign.Center;
        if (Lines.Max(l => Math.Abs(b.Right - l.Bounds.Right)) < FontSize * 0.5f) return TextAlign.Right;
        return TextAlign.Left;
    }
}

/// <summary>Formatting for an edited block. Null members keep the original value.</summary>
public sealed record TextStyle
{
    public string? FontFamily { get; init; }
    public bool? Bold { get; init; }
    public bool? Italic { get; init; }
    public float? FontSize { get; init; }
    public (byte R, byte G, byte B)? Color { get; init; }
    public float? Opacity { get; init; }
    public TextAlign? Alignment { get; init; }
}

public sealed record FontChoice(string Description, bool IsOriginalFont, bool IsSystemFont, bool IsStandardFont);

/// <summary>Result of an edit, telling the UI how faithfully the original typography was kept.</summary>
public sealed record TextEditResult(bool Applied, FontChoice Font, int LineCount, string? Warning);

/// <summary>
/// Reads and edits existing text. Text objects are grouped into lines and paragraphs; an edit removes the original
/// text objects and writes new ones in the same position, size, colour and z-order, reusing the original embedded
/// font whenever it contains every glyph needed, otherwise the same family from the system, otherwise a standard font.
/// </summary>
public static unsafe class TextEditor
{
    // ------------------------------------------------------------------ analysis

    /// <summary>All editable text blocks on a page (top-level text objects).</summary>
    public static List<TextBlock> GetBlocks(PdfDocument doc, int pageIndex)
        => doc.WithTextPage(pageIndex, (page, tp) => Analyze(page, tp));

    internal static List<TextBlock> Analyze(IntPtr page, IntPtr textPage)
    {
        var runs = ReadRuns(page, textPage);
        return GroupBlocks(GroupLines(runs));
    }

    internal static List<TextRun> ReadRuns(IntPtr page, IntPtr textPage)
    {
        var runs = new List<TextRun>();
        int n = FPDFPage_CountObjects(page);
        var nameBuf = new byte[256];
        for (int i = 0; i < n; i++)
        {
            var obj = FPDFPage_GetObject(page, i);
            if (FPDFPageObj_GetType(obj) != PageObjText) continue;
            int mode = FPDFTextObj_GetTextRenderMode(obj);
            if (mode == TextRenderInvisible) continue; // OCR layers are not visible text
            string text = ReadObjText(obj, textPage);
            if (string.IsNullOrWhiteSpace(text)) continue;
            float l, b, r, t;
            if (FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) == 0) continue;
            FsMatrix m;
            FPDFPageObj_GetMatrix(obj, &m);
            float size;
            FPDFTextObj_GetFontSize(obj, &size);
            float scale = MathF.Sqrt(m.C * m.C + m.D * m.D);
            var font = FPDFTextObj_GetFont(obj);
            string baseName = "", family = "";
            bool embedded = false, bold = false, italic = false;
            if (font != IntPtr.Zero)
            {
                fixed (byte* p = nameBuf)
                {
                    var len = (int)FPDFFont_GetBaseFontName(font, p, (nuint)nameBuf.Length);
                    if (len > 1) baseName = Encoding.UTF8.GetString(nameBuf, 0, Math.Min(len, nameBuf.Length) - 1);
                    len = (int)FPDFFont_GetFamilyName(font, p, (nuint)nameBuf.Length);
                    if (len > 1) family = Encoding.UTF8.GetString(nameBuf, 0, Math.Min(len, nameBuf.Length) - 1);
                }
                embedded = FPDFFont_GetIsEmbedded(font) != 0;
                var parsed = FontResolver.ParsePdfFontName(baseName, family);
                int weight = FPDFFont_GetWeight(font);
                int angle;
                bold = parsed.bold || weight >= 600;
                italic = parsed.italic || (FPDFFont_GetItalicAngle(font, &angle) != 0 && angle != 0);
                family = parsed.family;
            }
            uint cr = 0, cg = 0, cb = 0, ca = 255;
            FPDFPageObj_GetFillColor(obj, &cr, &cg, &cb, &ca);
            runs.Add(new TextRun
            {
                ObjectIndex = i, Text = text, Bounds = new RectF(l, b, r, t), Matrix = m, RawFontSize = size,
                FontSize = size * (scale > 0 ? scale : 1), Font = font, BaseFontName = baseName, FamilyName = family,
                Embedded = embedded, Bold = bold, Italic = italic, R = cr, G = cg, B = cb, A = ca, RenderMode = mode,
            });
        }
        return runs;
    }

    private static string ReadObjText(IntPtr obj, IntPtr textPage)
    {
        ulong len = FPDFTextObj_GetText(obj, textPage, null, new CULong(0)).Value;
        if (len <= 2) return "";
        var buf = new char[len / 2];
        fixed (char* p = buf) FPDFTextObj_GetText(obj, textPage, p, new CULong((nuint)len));
        return new string(buf, 0, (int)(len / 2) - 1).Replace("\r", "").Replace("\n", " ").Replace('\u0002', '-');
    }

    internal static List<TextLineInfo> GroupLines(List<TextRun> runs)
    {
        var lines = new List<TextLineInfo>();
        // Horizontal runs are grouped by baseline; rotated runs become single-run lines.
        var horiz = runs.Where(r => r.Horizontal).OrderByDescending(r => r.BaselineY).ThenBy(r => r.Bounds.Left).ToList();
        var used = new bool[horiz.Count];
        for (int i = 0; i < horiz.Count; i++)
        {
            if (used[i]) continue;
            var line = new TextLineInfo();
            line.Runs.Add(horiz[i]); used[i] = true;
            var seed = horiz[i];
            for (int j = i + 1; j < horiz.Count; j++)
            {
                if (used[j]) continue;
                var r = horiz[j];
                if (Math.Abs(r.BaselineY - seed.BaselineY) > seed.FontSize * 0.35f) { if (seed.BaselineY - r.BaselineY > seed.FontSize) break; continue; }
                if (Math.Abs(r.FontSize - seed.FontSize) > seed.FontSize * 0.25f) continue;
                line.Runs.Add(r); used[j] = true;
            }
            line.Runs.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
            // Split the line where there is a column-sized gap.
            var current = new TextLineInfo();
            foreach (var r in line.Runs)
            {
                var prev = current.Runs.Count > 0 ? current.Runs[^1] : null;
                bool afterBullet = prev != null && current.Runs.Count == 1 && IsBullet(prev.Text) && r.Bounds.Left - prev.Bounds.Right > seed.FontSize * 0.25f;
                if (prev != null && (afterBullet || r.Bounds.Left - prev.Bounds.Right > seed.FontSize * 2.2f))
                { lines.Add(current); current = new TextLineInfo(); }
                current.Runs.Add(r);
            }
            lines.Add(current);
        }
        foreach (var r in runs.Where(r => !r.Horizontal)) { var l = new TextLineInfo(); l.Runs.Add(r); lines.Add(l); }
        foreach (var l in lines) l.Text = JoinRuns(l.Runs);
        return lines;
    }

    internal static bool IsBullet(string t)
    {
        t = t.Trim();
        return t.Length is > 0 and <= 2 && !t.Any(char.IsLetterOrDigit) || t is "1." or "2." or "a)" ;
    }

    private static string JoinRuns(List<TextRun> runs)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0)
            {
                float gap = runs[i].Bounds.Left - runs[i - 1].Bounds.Right;
                if (gap > runs[i].FontSize * 0.12f && sb.Length > 0 && sb[^1] != ' ' && !runs[i].Text.StartsWith(' ')) sb.Append(' ');
            }
            sb.Append(runs[i].Text);
        }
        return sb.ToString().TrimEnd();
    }

    internal static List<TextBlock> GroupBlocks(List<TextLineInfo> lines)
    {
        var blocks = new List<TextBlock>();
        var ordered = lines.Where(l => l.Runs[0].Horizontal).OrderByDescending(l => l.Baseline).ThenBy(l => l.Bounds.Left).ToList();
        var open = new List<TextBlock>();
        foreach (var line in ordered)
        {
            var size = line.Runs[0].FontSize;
            TextBlock? target = null;
            bool bulletLine = IsBullet(line.Text);
            foreach (var b in open)
            {
                var last = b.Lines[^1];
                if (bulletLine || IsBullet(last.Text)) continue;
                float gap = last.Baseline - line.Baseline;
                if (gap < size * 0.8f || gap > size * 1.9f) continue;
                if (Math.Abs(last.Runs[0].FontSize - size) > size * 0.15f) continue;
                if (b.Lines.Count >= 2)
                {
                    float spacing = b.LineSpacing;
                    if (Math.Abs(gap - spacing) > spacing * 0.3f) continue;
                }
                var lb = line.Bounds; var bb = b.Bounds;
                bool leftAligned = Math.Abs(lb.Left - bb.Left) < size * 1.6f;
                bool centered = Math.Abs((lb.Left + lb.Right) / 2 - (bb.Left + bb.Right) / 2) < size;
                bool overlaps = lb.Left < bb.Right && lb.Right > bb.Left;
                if ((leftAligned || centered) && overlaps) { target = b; break; }
            }
            if (target == null) { target = new TextBlock(); blocks.Add(target); open.Add(target); }
            target.Lines.Add(line);
            // Blocks far above can no longer grow.
            open.RemoveAll(b => b.Lines[^1].Baseline - line.Baseline > size * 3);
        }
        foreach (var l in lines.Where(l => !l.Runs[0].Horizontal)) { var b = new TextBlock(); b.Lines.Add(l); blocks.Add(b); }
        return blocks;
    }

    public static TextBlock? HitTest(IEnumerable<TextBlock> blocks, float x, float y)
        => blocks.Where(b => b.Bounds.Contains(x, y, 2)).OrderBy(b => b.Bounds.Width * b.Bounds.Height).FirstOrDefault();

    // ------------------------------------------------------------------ editing

    /// <summary>Replaces a block's text (and optionally its style). One undo step.</summary>
    public static TextEditResult ReplaceText(PdfDocument doc, int pageIndex, TextBlock block, string newText, TextStyle? style = null)
    {
        style ??= new TextStyle();
        TextEditResult result = new(false, new FontChoice("", false, false, false), 0, null);
        var ids = block.ObjectIndices;
        var expected = block.Text;
        doc.EditPage(pageIndex, "Edit Text", page =>
        {
            var current = FindBlock(doc, pageIndex, page, ids, expected) ?? throw new InvalidOperationException("The text changed before the edit could be applied.");
            result = ApplyText(doc, page, current, newText, style);
            return result.Applied;
        });
        return result;
    }

    private static TextBlock? FindBlock(PdfDocument doc, int pageIndex, IntPtr page, int[] ids, string expectedText)
    {
        var tp = FPDFText_LoadPage(page);
        try
        {
            var blocks = Analyze(page, tp);
            return blocks.FirstOrDefault(b => b.ObjectIndices.SequenceEqual(ids))
                ?? blocks.FirstOrDefault(b => b.Text == expectedText);
        }
        finally { FPDFText_ClosePage(tp); }
    }

    private static TextEditResult ApplyText(PdfDocument doc, IntPtr page, TextBlock block, string newText, TextStyle style)
    {
        var first = block.First;
        bool bold = style.Bold ?? first.Bold, italic = style.Italic ?? first.Italic;
        float size = style.FontSize ?? first.FontSize;
        string family = style.FontFamily ?? first.FamilyName;
        bool styleChanged = style.FontFamily != null && !string.Equals(style.FontFamily, first.FamilyName, StringComparison.OrdinalIgnoreCase)
                            || style.Bold.HasValue && style.Bold != first.Bold || style.Italic.HasValue && style.Italic != first.Italic;

        // Characters the original font is known to draw (subset fonts only contain glyphs that were used).
        var known = new HashSet<char>();
        foreach (var r in block.Runs.Where(r => r.Font == first.Font)) foreach (var c in r.Text) known.Add(c);
        var fonts = ResolveFonts(doc, first, family, bold, italic, newText, known, styleChanged);
        var choice = fonts.Choice;

        var lines = Layout(newText, fonts, size, block, out float spacing);
        var align = style.Alignment ?? block.GuessAlignment();
        var bounds = block.Bounds;
        float boxWidth = Math.Max(bounds.Width, lines.Count == 0 ? 0 : lines.Max(l => l.width));
        var (cr, cg, cb) = style.Color.HasValue ? ((uint)style.Color.Value.R, (uint)style.Color.Value.G, (uint)style.Color.Value.B) : (first.R, first.G, first.B);
        uint alpha = style.Opacity.HasValue ? (uint)Math.Clamp(style.Opacity.Value * 255, 0, 255) : first.A;

        // Remember z-order position, then remove the original objects (highest index first).
        int insertAt = block.Runs.Min(rr => rr.ObjectIndex);
        foreach (var idx in block.Runs.Select(rr => rr.ObjectIndex).OrderByDescending(i => i))
        {
            var obj = FPDFPage_GetObject(page, idx);
            if (obj == IntPtr.Zero) continue;
            if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
        }

        float y = block.Lines[0].Baseline;
        int k = 0;
        foreach (var (text, width) in lines)
        {
            float x = align switch
            {
                TextAlign.Center => bounds.Left + (boxWidth - width) / 2,
                TextAlign.Right => bounds.Left + boxWidth - width,
                _ => bounds.Left,
            };
            // One text object per run of characters drawn by the same font.
            foreach (var (segment, font) in fonts.Segment(text))
            {
                foreach (var (piece, offset) in Pieces(doc, font, size, segment))
                {
                    var obj = FPDFPageObj_CreateTextObj(doc.Handle, font, size);
                    if (obj == IntPtr.Zero) throw new InvalidOperationException("Could not create text.");
                    fixed (char* p = piece + "\0") FPDFText_SetText(obj, p);
                    var m = new FsMatrix(1, 0, 0, 1, x + offset, y);
                    FPDFPageObj_SetMatrix(obj, &m);
                    FPDFPageObj_SetFillColor(obj, cr, cg, cb, alpha);
                    if (first.RenderMode != TextRenderFill && first.RenderMode != TextRenderInvisible) FPDFTextObj_SetTextRenderMode(obj, first.RenderMode);
                    FPDFPage_InsertObjectAtIndex(page, obj, (nuint)Math.Min(insertAt + k, FPDFPage_CountObjects(page)));
                    k++;
                }
                x += FontSet.Width(font, size, segment);
            }
            y -= spacing;
        }
        string? warning = fonts.FallbackUsed
            ? $"Some characters aren't in the original font; they were drawn with {fonts.FallbackDescription}."
            : choice.IsOriginalFont ? null
            : choice.IsSystemFont ? $"The original embedded font couldn't be reused, so the installed {choice.Description} was used."
            : "A standard PDF font was used because no matching installed font was found.";
        return new TextEditResult(true, choice, lines.Count, warning);
    }

    /// <summary>
    /// The fonts used to draw edited text: a primary font (the original embedded font when possible, else the same
    /// family installed on the system) plus per-character fallbacks for glyphs the primary font lacks.
    /// </summary>
    internal sealed class FontSet
    {
        public IntPtr Primary;
        public Func<char, bool> PrimaryHas = _ => true;
        public FontChoice Choice = new("", false, false, false);
        public readonly Dictionary<char, IntPtr> Fallback = new();
        public bool FallbackUsed => Fallback.Count > 0;
        public string FallbackDescription = "";

        public IntPtr FontFor(char c) => Fallback.TryGetValue(c, out var f) ? f : Primary;

        public IEnumerable<(string text, IntPtr font)> Segment(string text)
        {
            int start = 0;
            for (int i = 1; i <= text.Length; i++)
            {
                if (i == text.Length || FontFor(text[i]) != FontFor(text[start]) && !char.IsWhiteSpace(text[i]))
                {
                    if (i > start) yield return (text[start..i], FontFor(text[start]));
                    start = i;
                }
            }
        }

        public float Measure(float size, string s) => Segment(s).Sum(seg => Width(seg.font, size, seg.text));

        public static float Width(IntPtr font, float size, string s)
        {
            float total = 0;
            foreach (var c in s)
            {
                float w;
                total += FPDFFont_GetGlyphWidth(font, c, size, &w) != 0 ? w : size * 0.5f;
            }
            return total;
        }
    }

    private static FontSet ResolveFonts(PdfDocument doc, TextRun first, string family, bool bold, bool italic,
        string text, HashSet<char> known, bool styleChanged)
    {
        var set = new FontSet();
        var visible = text.Where(c => !char.IsWhiteSpace(c)).Distinct().ToList();

        // Same family installed, then metric-compatible substitutes, then wide-coverage fonts.
        var candidates = new List<SystemFontFace>();
        void Add(SystemFontFace? f) { if (f != null && !candidates.Any(c => c.FilePath == f.FilePath)) candidates.Add(f); }
        Add(FontResolver.Find(family, bold, italic));
        Add(FontResolver.FindSubstitute(family, bold, italic, FontResolver.LooksSerif(family), FontResolver.LooksMono(family)));
        foreach (var wide in FontResolver.WideCoverageFamilies) Add(FontResolver.Find(wide, bold, italic));

        if (!styleChanged && first.Font != IntPtr.Zero)
        {
            set.Primary = first.Font;
            set.PrimaryHas = first.Embedded
                ? c => known.Contains(c) || (!IsSubset(first.BaseFontName) && GlyphOk(first.Font, c))
                : c => FontResolver.IsWinAnsi(c.ToString()) || GlyphOk(first.Font, c);
            set.Choice = new FontChoice($"{first.FamilyName} (original font)", true, false, false);
        }
        else
        {
            // Primary: first candidate covering most characters (prefer the exact family on ties).
            var pick = candidates.Select((f, i) => (face: f, i, missing: FontResolver.MissingGlyphs(f, visible)))
                                 .Where(x => x.missing != null).OrderBy(x => x.missing!.Count == visible.Count ? 1 : 0).ThenBy(x => x.i).FirstOrDefault();
            if (pick.face != null && doc.GetOrLoadSystemFont(pick.face, simple: false) is var f && f != IntPtr.Zero)
            {
                var missing = pick.missing!;
                set.Primary = f;
                set.PrimaryHas = c => !missing.Contains(c);
                set.Choice = new FontChoice($"{pick.face.Family} {pick.face.SubFamily}".Trim(), false, true, false);
            }
            else
            {
                var std = FontResolver.StandardFontName(FontResolver.LooksSerif(family), FontResolver.LooksMono(family), bold, italic);
                set.Primary = doc.GetOrLoadStandardFont(std);
                set.PrimaryHas = c => FontResolver.IsWinAnsi(c.ToString());
                set.Choice = new FontChoice(std, false, false, true);
            }
        }

        // Per-character fallback (checked against font files, so unused fonts are never embedded).
        var missingChars = visible.Where(c => !set.PrimaryHas(c)).ToList();
        var used = new List<string>();
        foreach (var face in candidates)
        {
            if (missingChars.Count == 0) break;
            var lacks = FontResolver.MissingGlyphs(face, missingChars);
            if (lacks == null || lacks.Count == missingChars.Count) continue;
            var f = doc.GetOrLoadSystemFont(face);
            if (f == IntPtr.Zero) continue;
            foreach (var c in missingChars.Where(c => !lacks.Contains(c)).ToList()) { set.Fallback[c] = f; missingChars.Remove(c); }
            used.Add(face.Family);
        }
        set.FallbackDescription = string.Join(", ", used);
        return set;
    }

    /// <summary>
    /// Splits text at spaces for installed CID fonts (see <see cref="PdfDocument.IsCidSystemFont"/>): each word is placed
    /// at its measured offset, so no space glyph is written. Other fonts get the text as one piece.
    /// </summary>
    internal static IEnumerable<(string piece, float offset)> Pieces(PdfDocument doc, IntPtr font, float size, string text)
    {
        if (!doc.IsCidSystemFont(font) || !text.Contains(' ')) { if (text.Length > 0) yield return (text, 0); yield break; }
        float x = 0;
        int i = 0;
        while (i < text.Length)
        {
            if (text[i] == ' ') { x += FontSet.Width(font, size, " "); i++; continue; }
            int j = text.IndexOf(' ', i);
            if (j < 0) j = text.Length;
            var word = text[i..j];
            yield return (word, x);
            x += FontSet.Width(font, size, word);
            i = j;
        }
    }

    private static bool IsSubset(string baseFont) => baseFont.Length > 7 && baseFont[6] == '+';

    private static bool GlyphOk(IntPtr font, char c)
    {
        float w;
        return FPDFFont_GetGlyphWidth(font, c, 12, &w) != 0 && (w > 0 || c == ' ');
    }

    internal static float MeasureWidth(IntPtr font, float size, string s) => FontSet.Width(font, size, s);

    /// <summary>Wraps text to the block width (explicit newlines are kept).</summary>
    private static List<(string text, float width)> Layout(string text, FontSet fonts, float size, TextBlock block, out float spacing)
    {
        float scale = size / block.FontSize;
        spacing = block.LineSpacing * scale;
        if (spacing <= 0) spacing = size * 1.2f;
        var b = block.Bounds;
        // Single-line blocks may grow; paragraphs wrap at their current width.
        float maxWidth = block.Lines.Count > 1 ? b.Width * 1.02f : float.MaxValue;
        var result = new List<(string, float)>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var words = para.Split(' ');
            var line = new StringBuilder();
            foreach (var w in words)
            {
                var candidate = line.Length == 0 ? w : line + " " + w;
                if (line.Length > 0 && fonts.Measure(size, candidate) > maxWidth)
                {
                    var t = line.ToString();
                    result.Add((t, fonts.Measure(size, t)));
                    line.Clear().Append(w);
                }
                else { line.Clear().Append(candidate); }
            }
            var last = line.ToString();
            result.Add((last, fonts.Measure(size, last)));
        }
        return result;
    }

    /// <summary>Moves a block by (dx, dy) points.</summary>
    public static void MoveBlock(PdfDocument doc, int pageIndex, TextBlock block, float dx, float dy)
    {
        var ids = block.ObjectIndices;
        doc.EditPage(pageIndex, "Move Text", page =>
        {
            foreach (var i in ids)
            {
                var obj = FPDFPage_GetObject(page, i);
                if (obj != IntPtr.Zero && FPDFPageObj_GetType(obj) == PageObjText) FPDFPageObj_Transform(obj, 1, 0, 0, 1, dx, dy);
            }
            return true;
        });
    }

    public static void DeleteBlock(PdfDocument doc, int pageIndex, TextBlock block)
    {
        var ids = block.ObjectIndices;
        doc.EditPage(pageIndex, "Delete Text", page =>
        {
            foreach (var i in ids.OrderByDescending(i => i))
            {
                var obj = FPDFPage_GetObject(page, i);
                if (obj != IntPtr.Zero && FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
            }
            return true;
        });
    }

    /// <summary>Adds a new text box at (x, baselineY) in page space.</summary>
    public static void AddText(PdfDocument doc, int pageIndex, float x, float baselineY, string text, string family = "Helvetica",
        float size = 12, bool bold = false, bool italic = false, (byte R, byte G, byte B)? color = null, float opacity = 1)
    {
        doc.EditPage(pageIndex, "Add Text", page =>
        {
            var face = FontResolver.Find(family, bold, italic);
            IntPtr font = face != null ? doc.GetOrLoadSystemFont(face, simple: FontResolver.IsAscii(text)) : IntPtr.Zero;
            if (font == IntPtr.Zero)
            {
                bool serif = FontResolver.LooksSerif(family), mono = FontResolver.LooksMono(family);
                if (FontResolver.IsWinAnsi(text)) font = doc.GetOrLoadStandardFont(FontResolver.StandardFontName(serif, mono, bold, italic));
                else
                {
                    var sub = FontResolver.FindSubstitute(family, bold, italic, serif, mono);
                    font = sub != null ? doc.GetOrLoadSystemFont(sub) : doc.GetOrLoadStandardFont("Helvetica");
                }
            }
            var c = color ?? ((byte)0, (byte)0, (byte)0);
            float y = baselineY;
            foreach (var line in text.Replace("\r", "").Split('\n'))
            {
                foreach (var (piece, offset) in Pieces(doc, font, size, line))
                {
                    var obj = FPDFPageObj_CreateTextObj(doc.Handle, font, size);
                    fixed (char* p = piece + "\0") FPDFText_SetText(obj, p);
                    var m = new FsMatrix(1, 0, 0, 1, x + offset, y);
                    FPDFPageObj_SetMatrix(obj, &m);
                    FPDFPageObj_SetFillColor(obj, c.R, c.G, c.B, (uint)Math.Clamp(opacity * 255, 0, 255));
                    FPDFPage_InsertObject(page, obj);
                }
                y -= size * 1.2f;
            }
            return true;
        });
    }
}
