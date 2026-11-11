using System.Text;
using System.Text.RegularExpressions;

namespace PdfStudio.Core.Conversion;

/// <summary>Format-neutral rich document used for Word/Excel/PowerPoint/text exports.</summary>
public sealed class DocModel
{
    public string Title { get; set; } = "";
    public List<DocSection> Sections { get; } = new();
    public IEnumerable<DocBlock> AllBlocks => Sections.SelectMany(s => s.Blocks);

    public string ToPlainText()
    {
        var sb = new StringBuilder();
        foreach (var s in Sections)
        {
            foreach (var b in s.Blocks) b.AppendText(sb);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }
}

/// <summary>A page (preserve-layout mode) or a logical section (flow mode).</summary>
public sealed class DocSection
{
    /// <summary>Page size in points (0 = default A4/Letter).</summary>
    public float WidthPt { get; set; }
    public float HeightPt { get; set; }
    public List<DocBlock> Blocks { get; } = new();
}

public sealed record TextSpan(string Text, bool Bold = false, bool Italic = false, float? SizePt = null, string? Font = null, string? ColorHex = null, string? Link = null);

/// <summary>Absolute position on the page (points, top-left origin) for preserve-layout output.</summary>
public sealed record Placement(float X, float Y, float Width, float Height);

public abstract class DocBlock
{
    public Placement? Position { get; set; }
    public int? SourcePage { get; set; }
    public abstract void AppendText(StringBuilder sb);
}

public sealed class ParagraphBlock : DocBlock
{
    public List<TextSpan> Spans { get; } = new();
    public int HeadingLevel { get; set; }         // 0 = body
    public int ListLevel { get; set; } = -1;      // -1 = not a list
    public bool Numbered { get; set; }
    public string Alignment { get; set; } = "left";
    public float? SpaceAfterPt { get; set; }
    public string Text => string.Concat(Spans.Select(s => s.Text));
    public ParagraphBlock() { }
    public ParagraphBlock(string text, int heading = 0) { Spans.Add(new TextSpan(text)); HeadingLevel = heading; }
    public override void AppendText(StringBuilder sb)
    {
        if (HeadingLevel > 0) sb.AppendLine().Append(new string('#', 0));
        if (ListLevel >= 0) sb.Append(new string(' ', ListLevel * 2)).Append(Numbered ? "1. " : "• ");
        sb.AppendLine(Text);
    }
}

public sealed class TableBlock : DocBlock
{
    public List<List<string>> Rows { get; } = new();
    public bool HeaderRow { get; set; } = true;
    public override void AppendText(StringBuilder sb)
    {
        foreach (var r in Rows) sb.AppendLine(string.Join("\t", r));
        sb.AppendLine();
    }
}

public sealed class ImageBlock : DocBlock
{
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public string ContentType { get; init; } = "image/png";
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    /// <summary>Display width in points.</summary>
    public float WidthPt { get; set; }
    public string? AltText { get; set; }
    public override void AppendText(StringBuilder sb) { if (!string.IsNullOrEmpty(AltText)) sb.AppendLine($"[Image: {AltText}]"); }
}

public sealed class PageBreakBlock : DocBlock
{
    public override void AppendText(StringBuilder sb) => sb.AppendLine();
}

/// <summary>Converts Markdown (as produced by AI answers) into a DocModel: headings, lists, tables, bold/italic.</summary>
public static partial class MarkdownToDoc
{
    public static DocModel Convert(string markdown, string title = "")
    {
        var doc = new DocModel { Title = title };
        var sec = new DocSection();
        doc.Sections.Add(sec);
        var lines = markdown.Replace("\r", "").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith("```"))
            {
                var code = new StringBuilder();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```"); i++) code.AppendLine(lines[i]);
                var p = new ParagraphBlock(); p.Spans.Add(new TextSpan(code.ToString().TrimEnd(), Font: "Consolas")); sec.Blocks.Add(p);
                continue;
            }
            var h = HeadingRx().Match(t);
            if (h.Success) { var p = new ParagraphBlock { HeadingLevel = Math.Min(4, h.Groups[1].Length) }; p.Spans.AddRange(Inline(h.Groups[2].Value)); sec.Blocks.Add(p); continue; }
            if (t.StartsWith('|') && i + 1 < lines.Length && TableSepRx().IsMatch(lines[i + 1].Trim()))
            {
                var table = new TableBlock();
                table.Rows.Add(SplitRow(t));
                for (i += 2; i < lines.Length && lines[i].Trim().StartsWith('|'); i++) table.Rows.Add(SplitRow(lines[i].Trim()));
                i--;
                sec.Blocks.Add(table);
                continue;
            }
            if (t is "---" or "***") { continue; }
            var li = ListRx().Match(line);
            if (li.Success)
            {
                var p = new ParagraphBlock { ListLevel = Math.Min(4, li.Groups[1].Value.Replace("\t", "  ").Length / 2), Numbered = char.IsDigit(li.Groups[2].Value[0]) };
                p.Spans.AddRange(Inline(li.Groups[3].Value));
                sec.Blocks.Add(p);
                continue;
            }
            if (t.StartsWith("> ")) { var q = new ParagraphBlock(); q.Spans.AddRange(Inline(t[2..]).Select(s => s with { Italic = true })); sec.Blocks.Add(q); continue; }
            // Merge consecutive text lines into one paragraph.
            var para = new StringBuilder(t);
            while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0 && !IsBlockStart(lines[i + 1])) para.Append(' ').Append(lines[++i].Trim());
            var pb = new ParagraphBlock(); pb.Spans.AddRange(Inline(para.ToString())); sec.Blocks.Add(pb);
        }
        return doc;
    }

    private static bool IsBlockStart(string l)
    {
        var t = l.Trim();
        return HeadingRx().IsMatch(t) || t.StartsWith('|') || t.StartsWith("```") || ListRx().IsMatch(l) || t.StartsWith("> ");
    }

    private static List<string> SplitRow(string row) => row.Trim().Trim('|').Split('|').Select(c => StripInline(c.Trim())).ToList();

    public static IEnumerable<TextSpan> Inline(string s)
    {
        // **bold**, *italic*, `code`, [text](url)
        int i = 0;
        var buf = new StringBuilder();
        bool bold = false, italic = false;
        var spans = new List<TextSpan>();
        void Flush() { if (buf.Length > 0) { spans.Add(new TextSpan(buf.ToString(), bold, italic)); buf.Clear(); } }
        while (i < s.Length)
        {
            if (s.AsSpan(i).StartsWith("**") || s.AsSpan(i).StartsWith("__")) { Flush(); bold = !bold; i += 2; continue; }
            if ((s[i] == '*' || s[i] == '_') && (i + 1 < s.Length && s[i + 1] != ' ' || italic) && !(s[i] == '_' && i > 0 && char.IsLetterOrDigit(s[i - 1]))) { Flush(); italic = !italic; i++; continue; }
            if (s[i] == '`') { Flush(); int e = s.IndexOf('`', i + 1); if (e > i) { spans.Add(new TextSpan(s[(i + 1)..e], Font: "Consolas")); i = e + 1; continue; } }
            if (s[i] == '[')
            {
                var m = LinkRx().Match(s, i);
                if (m.Success && m.Index == i) { Flush(); spans.Add(new TextSpan(m.Groups[1].Value, bold, italic, Link: m.Groups[2].Value)); i += m.Length; continue; }
            }
            buf.Append(s[i]); i++;
        }
        Flush();
        return spans;
    }

    public static string StripInline(string s) => string.Concat(Inline(s).Select(x => x.Text));

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")] private static partial Regex HeadingRx();
    [GeneratedRegex(@"^\|?\s*:?-{3,}")] private static partial Regex TableSepRx();
    [GeneratedRegex(@"^(\s*)([-*+•]|\d+[.)])\s+(.*)$")] private static partial Regex ListRx();
    [GeneratedRegex(@"\[([^\]]+)\]\(([^)]+)\)")] private static partial Regex LinkRx();
}
