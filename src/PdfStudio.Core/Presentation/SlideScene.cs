namespace PdfStudio.Core.Presentation;

/// <summary>RGB colour "RRGGBB" (+ optional alpha 0..1).</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Parse(string hex)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
        if (hex.Length < 6) return new Rgb(0, 0, 0);
        return new Rgb(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
    }
    public string Hex => $"{R:X2}{G:X2}{B:X2}";
    public override string ToString() => "#" + Hex;
    public double Luminance
    {
        get
        {
            static double C(byte v) { double c = v / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
            return 0.2126 * C(R) + 0.7152 * C(G) + 0.0722 * C(B);
        }
    }
    public static double Contrast(Rgb a, Rgb b) { double l1 = a.Luminance, l2 = b.Luminance; return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05); }
    public Rgb Mix(Rgb o, double t) => new((byte)(R + (o.R - R) * t), (byte)(G + (o.G - G) * t), (byte)(B + (o.B - B) * t));
    public static readonly Rgb White = new(255, 255, 255), Black = new(0, 0, 0);
}

public enum ShapeKind { Rect, RoundRect, Ellipse, Line, Chevron, RightArrow, Triangle, Diamond, Hexagon, Pentagon }
public enum TextAnchor { Top, Middle, Bottom }
public enum TextAlignment { Left, Center, Right, Justify }

public sealed record Fill
{
    public Rgb Color { get; init; }
    public double Opacity { get; init; } = 1;
    /// <summary>Optional linear gradient end colour.</summary>
    public Rgb? GradientTo { get; init; }
    public double GradientAngle { get; init; } = 90;
    /// <summary>Opacity at the gradient end (defaults to <see cref="Opacity"/>).</summary>
    public double? GradientToOpacity { get; init; }
    public static Fill Solid(Rgb c, double opacity = 1) => new() { Color = c, Opacity = opacity };
}

public sealed record Run(string Text, bool Bold = false, bool Italic = false, Rgb? Color = null, double? Size = null, string? Font = null);

public sealed record TextParagraph
{
    public List<Run> Runs { get; init; } = new();
    public TextAlignment Align { get; init; } = TextAlignment.Left;
    /// <summary>Bullet character (null = none) and indent level.</summary>
    public string? Bullet { get; init; }
    public Rgb? BulletColor { get; init; }
    public int Level { get; init; }
    public double SpaceBeforePt { get; init; }
    public double SpaceAfterPt { get; init; } = 4;
    public double LineSpacing { get; init; } = 1.0;
    public string Text => string.Concat(Runs.Select(r => r.Text));
    public static TextParagraph Of(string text, TextAlignment align = TextAlignment.Left) => new() { Runs = { new Run(text) }, Align = align };
}

/// <summary>A text body: default font/size/colour for its runs plus box behaviour.</summary>
public sealed record TextBody
{
    public List<TextParagraph> Paragraphs { get; init; } = new();
    public string Font { get; init; } = "Calibri";
    public double Size { get; init; } = 18;
    public Rgb Color { get; init; } = Rgb.Black;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public TextAnchor Anchor { get; init; } = TextAnchor.Top;
    public double InsetPt { get; init; } = 4;
    public double LetterSpacing { get; init; }
    public bool AllCaps { get; init; }
    /// <summary>Role, for validation rules (title text has stricter clipping checks).</summary>
    public string Role { get; init; } = "body";
}

public abstract record SceneElement
{
    public double X { get; init; }
    public double Y { get; init; }
    public double W { get; init; }
    public double H { get; init; }
    public string Name { get; init; } = "";
    public double Rotation { get; init; }
}

public sealed record ShapeElement : SceneElement
{
    public ShapeKind Kind { get; init; } = ShapeKind.Rect;
    public Fill? Fill { get; init; }
    public Rgb? Stroke { get; init; }
    public double StrokeWidth { get; init; }
    /// <summary>Corner radius as a fraction of the shorter side (RoundRect).</summary>
    public double Corner { get; init; } = 0.12;
    public TextBody? Text { get; init; }
    public bool Shadow { get; init; }
}

public enum ImageShape { Rect, RoundRect, Ellipse }

public sealed record ImageElement : SceneElement
{
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public string ContentType { get; init; } = "image/png";
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    /// <summary>Crop fractions (l, t, r, b) applied so the image fills the frame without distortion.</summary>
    public (double L, double T, double R, double B) Crop { get; init; }
    public ImageShape Shape { get; init; } = ImageShape.Rect;
    public string? AltText { get; init; }
    public Rgb? Border { get; init; }

    /// <summary>A "cover" crop for the frame: keeps aspect ratio, centres.</summary>
    public static (double, double, double, double) CoverCrop(int pw, int ph, double fw, double fh)
    {
        if (pw <= 0 || ph <= 0 || fw <= 0 || fh <= 0) return (0, 0, 0, 0);
        double ia = (double)pw / ph, fa = fw / fh;
        if (ia > fa) { double keep = fa / ia; double c = (1 - keep) / 2; return (c, 0, c, 0); }
        else { double keep = ia / fa; double c = (1 - keep) / 2; return (0, c, 0, c); }
    }
}

public sealed record TableElement : SceneElement
{
    public List<List<string>> Rows { get; init; } = new();
    public string Font { get; init; } = "Calibri";
    public double Size { get; init; } = 14;
    public Rgb HeaderFill { get; init; }
    public Rgb HeaderText { get; init; } = Rgb.White;
    public Rgb BodyFill { get; init; } = Rgb.White;
    public Rgb BandFill { get; init; } = new(245, 245, 245);
    public Rgb BodyText { get; init; } = Rgb.Black;
    public Rgb Border { get; init; } = new(220, 220, 220);
}

public enum ChartKind { Column, Bar, Line, Pie, Doughnut }

public sealed record ChartSeries(string Name, List<double> Values);

public sealed record ChartElement : SceneElement
{
    public ChartKind Kind { get; init; } = ChartKind.Column;
    public List<string> Categories { get; init; } = new();
    public List<ChartSeries> Series { get; init; } = new();
    public List<Rgb> Colors { get; init; } = new();
    public string Font { get; init; } = "Calibri";
    public Rgb TextColor { get; init; } = Rgb.Black;
    public double FontSize { get; init; } = 12;
    public string? Title { get; init; }
    public bool ShowValues { get; init; } = true;
}

/// <summary>One slide: background, elements (in z-order), speaker notes.</summary>
public sealed class SlideScene
{
    public double Width { get; init; } = 960;   // points (13.333 in)
    public double Height { get; init; } = 540;  // points (7.5 in)
    public Fill Background { get; set; } = Fill.Solid(Rgb.White);
    public byte[]? BackgroundImage { get; set; }
    public List<SceneElement> Elements { get; } = new();
    public string? Notes { get; set; }
    public string LayoutName { get; set; } = "";
    public string Title { get; set; } = "";
}
