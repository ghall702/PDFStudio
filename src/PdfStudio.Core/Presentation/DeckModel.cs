using System.Collections.Concurrent;
using SkiaSharp;

namespace PdfStudio.Core.Presentation;

public static class SlideLayouts
{
    public const string Title = "title", Section = "section", Agenda = "agenda", Bullets = "bullets", TwoColumn = "two-column", ThreeColumns = "three-columns",
        ImageLeft = "image-left", ImageRight = "image-right", FullImage = "full-image", Quote = "quote", Timeline = "timeline", Process = "process",
        Chart = "chart", Table = "table", Stats = "stats", Comparison = "comparison", Conclusion = "conclusion", References = "references";

    public static readonly string[] All = { Title, Section, Agenda, Bullets, TwoColumn, ThreeColumns, ImageLeft, ImageRight, FullImage, Quote, Timeline, Process, Chart, Table, Stats, Comparison, Conclusion, References };

    public static string Describe(string layout) => layout switch
    {
        Title => "Title slide", Section => "Section divider", Agenda => "Agenda", Bullets => "Key points", TwoColumn => "Two columns", ThreeColumns => "Three cards",
        ImageLeft => "Image + text", ImageRight => "Text + image", FullImage => "Full-bleed image", Quote => "Quote", Timeline => "Timeline", Process => "Process flow",
        Chart => "Chart", Table => "Table", Stats => "Big numbers", Comparison => "Comparison", Conclusion => "Conclusion", References => "References", _ => layout,
    };

    public static bool UsesImage(string layout) => layout is ImageLeft or ImageRight or FullImage or Title or Bullets;
}

public sealed class ColumnContent { public string Heading { get; set; } = ""; public List<string> Points { get; set; } = new(); }
public sealed class StepItem { public string Label { get; set; } = ""; public string Title { get; set; } = ""; public string Text { get; set; } = ""; }
public sealed class StatItem { public string Value { get; set; } = ""; public string Label { get; set; } = ""; }
public sealed class ChartContent
{
    public ChartKind Kind { get; set; } = ChartKind.Column;
    public List<string> Categories { get; set; } = new();
    public List<ChartSeries> Series { get; set; } = new();
    public string? Takeaway { get; set; }
}

/// <summary>What a slide says (content), independent of how it looks (DesignSpec) — so the theme can change freely.</summary>
public sealed class SlideContent
{
    public string Layout { get; set; } = SlideLayouts.Bullets;
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public List<string> Bullets { get; set; } = new();
    public List<ColumnContent> Columns { get; set; } = new();
    public List<StepItem> Steps { get; set; } = new();
    public List<StatItem> Stats { get; set; } = new();
    public ChartContent? Chart { get; set; }
    public List<List<string>> Table { get; set; } = new();
    public string? Quote { get; set; }
    public string? Attribution { get; set; }
    /// <summary>Description of the wanted image (used as the AI image prompt, or to pick a source image).</summary>
    public string? ImageIdea { get; set; }
    public byte[]? Image { get; set; }
    public int ImagePixelWidth { get; set; }
    public int ImagePixelHeight { get; set; }
    public string? ImageSource { get; set; } // "pdf", "ai", "user"
    public string Notes { get; set; } = "";
    public List<int> SourcePages { get; set; } = new();
    public List<string> References { get; set; } = new();
}

public sealed class OutlineSlide
{
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public List<string> KeyPoints { get; set; } = new();
    public string Layout { get; set; } = SlideLayouts.Bullets;
    public string Visual { get; set; } = "";
    public List<int> SourcePages { get; set; } = new();
}

public sealed class DeckOutline
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public List<OutlineSlide> Slides { get; set; } = new();
}

/// <summary>Measures and wraps text with the real font (via Skia) so layouts fit and overflow is detected.</summary>
public static class TextMeasurer
{
    private static readonly ConcurrentDictionary<(string, bool, bool), SKTypeface> Faces = new();

    public static SKTypeface Face(string family, bool bold = false, bool italic = false)
        => Faces.GetOrAdd((family, bold, italic), k =>
        {
            var weight = k.Item2 || k.Item1.Contains("Semibold", StringComparison.OrdinalIgnoreCase) || k.Item1.Contains("SemiBold", StringComparison.Ordinal) ? SKFontStyleWeight.Bold
                : k.Item1.Contains("Light", StringComparison.OrdinalIgnoreCase) ? SKFontStyleWeight.Light : SKFontStyleWeight.Normal;
            var name = k.Item1.Replace(" Semibold", "").Replace(" SemiBold", "").Replace(" Light", "");
            var tf = SKTypeface.FromFamilyName(k.Item1, new SKFontStyle(weight, SKFontStyleWidth.Normal, k.Item3 ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright));
            if (tf == null || !string.Equals(tf.FamilyName, k.Item1, StringComparison.OrdinalIgnoreCase))
                tf = SKTypeface.FromFamilyName(name, new SKFontStyle(weight, SKFontStyleWidth.Normal, k.Item3 ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright)) ?? tf;
            return tf ?? SKTypeface.Default;
        });

    public static bool IsInstalled(string family)
    {
        var tf = SKTypeface.FromFamilyName(family);
        var baseName = family.Replace(" Semibold", "").Replace(" SemiBold", "").Replace(" Light", "");
        return tf != null && (tf.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase) || tf.FamilyName.Equals(baseName, StringComparison.OrdinalIgnoreCase));
    }

    public static float Width(string text, string font, double size, bool bold = false, bool italic = false, double letterSpacing = 0)
    {
        using var f = new SKFont(Face(font, bold, italic), (float)size);
        return f.MeasureText(text) + (float)(letterSpacing * Math.Max(0, text.Length - 1));
    }

    /// <summary>Greedy word wrap; returns lines.</summary>
    public static List<string> Wrap(string text, string font, double size, double maxWidth, bool bold = false, bool italic = false, double letterSpacing = 0)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var cur = "";
            foreach (var w in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var cand = cur.Length == 0 ? w : cur + " " + w;
                if (cur.Length > 0 && Width(cand, font, size, bold, italic, letterSpacing) > maxWidth) { lines.Add(cur); cur = w; }
                else cur = cand;
            }
            lines.Add(cur);
        }
        return lines;
    }

    /// <summary>Height a text body needs inside a box of width <paramref name="width"/> (insets included).</summary>
    public static double Height(TextBody body, double width, out double widestLine)
    {
        double h = 0; widestLine = 0;
        double inner = width - body.InsetPt * 2;
        foreach (var p in body.Paragraphs)
        {
            double size = p.Runs.FirstOrDefault()?.Size ?? body.Size;
            bool bold = body.Bold || p.Runs.Any(r => r.Bold);
            double indent = p.Bullet != null ? body.Size * 0.9 + p.Level * body.Size * 1.4 : p.Level * body.Size * 1.4;
            var text = body.AllCaps ? p.Text.ToUpperInvariant() : p.Text;
            var lines = Wrap(text, p.Runs.FirstOrDefault()?.Font ?? body.Font, size, inner - indent, bold, body.Italic, body.LetterSpacing);
            foreach (var l in lines) widestLine = Math.Max(widestLine, Width(l, body.Font, size, bold, body.Italic, body.LetterSpacing) + indent);
            h += p.SpaceBeforePt + lines.Count * size * 1.2 * p.LineSpacing + p.SpaceAfterPt;
        }
        return h + body.InsetPt * 2;
    }

    /// <summary>Largest size in [min, max] at which the body fits the box (min if nothing fits).</summary>
    public static double Fit(Func<double, TextBody> make, double w, double h, double max, double min)
    {
        for (double s = max; s >= min; s -= 1)
            if (Height(make(s), w, out var widest) <= h && widest <= w + 0.5) return s;
        return min;
    }
}
