namespace PdfStudio.Core.Presentation;

public enum TitleStyle { LeftLarge, Centered, Split, Banner, Editorial }
public enum DecorStyle { None, Lines, Bars, Corners, Blobs, Dots, Grid, Frame }
public enum ImageTreatment { Rounded, Square, Circle, Framed, FullBleed }
public enum BackgroundStyle { Solid, Gradient, Tinted }

/// <summary>
/// A complete visual system for a deck. Templates and AI-generated designs are both DesignSpecs, rendered by the same
/// layout engine, so a design is consistent across every slide and repeatable.
/// </summary>
public sealed record DesignSpec
{
    public string Id { get; init; } = "custom";
    public string Name { get; init; } = "Custom";
    public string Category { get; init; } = "Custom";
    public string Description { get; init; } = "";

    public Rgb Background { get; init; } = Rgb.White;
    public Rgb Surface { get; init; } = Rgb.Parse("F3F4F6");
    public Rgb Primary { get; init; } = Rgb.Parse("2563EB");
    public Rgb Secondary { get; init; } = Rgb.Parse("7C3AED");
    public Rgb Accent { get; init; } = Rgb.Parse("F59E0B");
    public Rgb Text { get; init; } = Rgb.Parse("111827");
    public Rgb MutedText { get; init; } = Rgb.Parse("6B7280");
    /// <summary>Background for title/section slides (often the primary or a dark tone).</summary>
    public Rgb FeatureBackground { get; init; } = Rgb.Parse("111827");
    public Rgb FeatureText { get; init; } = Rgb.White;

    public string HeadingFont { get; init; } = "Segoe UI Semibold";
    public string BodyFont { get; init; } = "Segoe UI";
    public bool HeadingUppercase { get; init; }
    public double HeadingLetterSpacing { get; init; }
    public double TitleSize { get; init; } = 40;
    public double HeadingSize { get; init; } = 32;
    public double BodySize { get; init; } = 20;
    public double Margin { get; init; } = 56;

    public TitleStyle TitleStyle { get; init; } = TitleStyle.LeftLarge;
    public DecorStyle Decor { get; init; } = DecorStyle.Lines;
    public ImageTreatment Images { get; init; } = ImageTreatment.Rounded;
    public BackgroundStyle BackgroundStyle { get; init; } = BackgroundStyle.Solid;
    /// <summary>0 = square corners, 0.5 = pill.</summary>
    public double Corner { get; init; } = 0.12;
    public bool CardShadows { get; init; } = true;
    public string BulletChar { get; init; } = "•";
    public List<Rgb> ChartColors { get; init; } = new();

    public IReadOnlyList<Rgb> Palette => ChartColors.Count > 0 ? ChartColors : new[] { Primary, Secondary, Accent, Primary.Mix(Rgb.White, 0.4), Secondary.Mix(Rgb.White, 0.4), Accent.Mix(Rgb.Black, 0.2) };
    public PptxTheme ToTheme() => new(Name, Text, Background, FeatureBackground, Surface, Palette.Take(6).ToArray(), HeadingFont, BodyFont);
}

/// <summary>Built-in templates: distinct palettes, typography and composition (title style, decoration, image shape).</summary>
public static class TemplateLibrary
{
    private static Rgb H(string s) => Rgb.Parse(s);

    public static IReadOnlyList<DesignSpec> All { get; } = new List<DesignSpec>
    {
        new() { Id = "minimal-modern", Name = "Minimal", Category = "Minimal & Modern", Description = "Clean layouts, light typography, a single blue accent.",
            Background = H("FFFFFF"), Surface = H("F4F6F8"), Primary = H("0A84FF"), Secondary = H("5E5CE6"), Accent = H("30D158"), Text = H("1C1C1E"), MutedText = H("6E6E73"),
            FeatureBackground = H("F4F6F8"), FeatureText = H("1C1C1E"), HeadingFont = "Segoe UI Light", BodyFont = "Segoe UI", TitleSize = 48, HeadingSize = 34,
            TitleStyle = TitleStyle.LeftLarge, Decor = DecorStyle.Lines, Images = ImageTreatment.Rounded, Corner = 0.06, CardShadows = false },
        new() { Id = "minimal-mono", Name = "Monochrome", Category = "Minimal & Modern", Description = "Off-white and charcoal with an orange signal colour and spaced capitals.",
            Background = H("FAF9F7"), Surface = H("EFEDE9"), Primary = H("1F1F1F"), Secondary = H("8A8580"), Accent = H("FF6B2C"), Text = H("1F1F1F"), MutedText = H("77726D"),
            FeatureBackground = H("1F1F1F"), FeatureText = H("FAF9F7"), HeadingFont = "Bahnschrift", BodyFont = "Corbel", HeadingUppercase = true, HeadingLetterSpacing = 2,
            TitleSize = 44, HeadingSize = 28, TitleStyle = TitleStyle.Split, Decor = DecorStyle.None, Images = ImageTreatment.Square, Corner = 0, CardShadows = false },
        new() { Id = "corporate-navy", Name = "Corporate Navy", Category = "Corporate & Professional", Description = "Navy and teal for meetings, reports and training.",
            Background = H("FFFFFF"), Surface = H("EEF2F7"), Primary = H("0B2545"), Secondary = H("13A89E"), Accent = H("F2A541"), Text = H("0B2545"), MutedText = H("5B6B7F"),
            FeatureBackground = H("0B2545"), FeatureText = H("FFFFFF"), HeadingFont = "Calibri", BodyFont = "Calibri", TitleSize = 44, HeadingSize = 32,
            TitleStyle = TitleStyle.Banner, Decor = DecorStyle.Bars, Images = ImageTreatment.Framed, Corner = 0.04 },
        new() { Id = "corporate-slate", Name = "Slate", Category = "Corporate & Professional", Description = "Graphite gradient feature slides, crisp white content slides.",
            Background = H("FFFFFF"), Surface = H("F1F5F9"), Primary = H("334155"), Secondary = H("0EA5E9"), Accent = H("22C55E"), Text = H("0F172A"), MutedText = H("64748B"),
            FeatureBackground = H("1E293B"), FeatureText = H("F8FAFC"), HeadingFont = "Segoe UI Semibold", BodyFont = "Segoe UI", TitleStyle = TitleStyle.LeftLarge,
            Decor = DecorStyle.Corners, Images = ImageTreatment.Rounded, BackgroundStyle = BackgroundStyle.Gradient, Corner = 0.08 },
        new() { Id = "education-bright", Name = "Bright Classroom", Category = "Education", Description = "Friendly teal, coral and sunflower with big, readable type.",
            Background = H("FFFBF2"), Surface = H("FFFFFF"), Primary = H("0F9D9A"), Secondary = H("FF6F59"), Accent = H("FFC145"), Text = H("23303B"), MutedText = H("5A6875"),
            FeatureBackground = H("0B7471"), FeatureText = H("FFFFFF"), HeadingFont = "Trebuchet MS", BodyFont = "Segoe UI", TitleSize = 46, HeadingSize = 34, BodySize = 22,
            TitleStyle = TitleStyle.Centered, Decor = DecorStyle.Blobs, Images = ImageTreatment.Rounded, Corner = 0.18 },
        new() { Id = "education-pastel", Name = "Pastel Learning", Category = "Education", Description = "Soft pastels, rounded cards and clear structure for lessons.",
            Background = H("F7F4FF"), Surface = H("FFFFFF"), Primary = H("6D5BD0"), Secondary = H("4CB5AE"), Accent = H("F49FBC"), Text = H("2D2A3E"), MutedText = H("6B6880"),
            FeatureBackground = H("6D5BD0"), FeatureText = H("FFFFFF"), HeadingFont = "Candara", BodyFont = "Candara", TitleSize = 46, HeadingSize = 34, BodySize = 22,
            TitleStyle = TitleStyle.LeftLarge, Decor = DecorStyle.Dots, Images = ImageTreatment.Rounded, Corner = 0.2 },
        new() { Id = "creative-bold", Name = "Bold Colour", Category = "Creative & Colourful", Description = "Magenta-to-violet gradients, bold headings and expressive shapes.",
            Background = H("FFFFFF"), Surface = H("FDF2F8"), Primary = H("D6246E"), Secondary = H("6A2BD9"), Accent = H("FFB000"), Text = H("1A1033"), MutedText = H("6B5A80"),
            FeatureBackground = H("6A2BD9"), FeatureText = H("FFFFFF"), HeadingFont = "Franklin Gothic Medium", BodyFont = "Segoe UI", TitleSize = 54, HeadingSize = 36,
            TitleStyle = TitleStyle.Split, Decor = DecorStyle.Blobs, Images = ImageTreatment.Circle, BackgroundStyle = BackgroundStyle.Gradient, Corner = 0.22 },
        new() { Id = "editorial-elegant", Name = "Editorial", Category = "Elegant & Editorial", Description = "Magazine typography, gold accents, generous whitespace and full-bleed photos.",
            Background = H("FBF8F3"), Surface = H("F2ECE2"), Primary = H("1D1D1B"), Secondary = H("8C6D46"), Accent = H("B8893B"), Text = H("1D1D1B"), MutedText = H("6F675C"),
            FeatureBackground = H("1D1D1B"), FeatureText = H("FBF8F3"), HeadingFont = "Georgia", BodyFont = "Constantia", TitleSize = 52, HeadingSize = 36,
            TitleStyle = TitleStyle.Editorial, Decor = DecorStyle.Lines, Images = ImageTreatment.FullBleed, Corner = 0, CardShadows = false },
        new() { Id = "dark-contemporary", Name = "Midnight", Category = "Dark & Contemporary", Description = "Deep charcoal, luminous cyan and violet highlights.",
            Background = H("0E1116"), Surface = H("1A1F29"), Primary = H("22D3EE"), Secondary = H("A78BFA"), Accent = H("F472B6"), Text = H("F3F4F6"), MutedText = H("9CA3AF"),
            FeatureBackground = H("0E1116"), FeatureText = H("F3F4F6"), HeadingFont = "Segoe UI Semibold", BodyFont = "Segoe UI", TitleSize = 50, HeadingSize = 34,
            TitleStyle = TitleStyle.LeftLarge, Decor = DecorStyle.Dots, Images = ImageTreatment.Rounded, BackgroundStyle = BackgroundStyle.Gradient, Corner = 0.1, CardShadows = false },
        new() { Id = "infographic", Name = "Infographic", Category = "Infographic", Description = "Data-first: numbered steps, big statistics and colour-coded categories.",
            Background = H("FFFFFF"), Surface = H("F5F7FA"), Primary = H("1565C0"), Secondary = H("00A86B"), Accent = H("FF7A00"), Text = H("1B2733"), MutedText = H("5F6F80"),
            FeatureBackground = H("1565C0"), FeatureText = H("FFFFFF"), HeadingFont = "Bahnschrift SemiBold", BodyFont = "Segoe UI", TitleSize = 46, HeadingSize = 32,
            TitleStyle = TitleStyle.Banner, Decor = DecorStyle.Grid, Images = ImageTreatment.Rounded, Corner = 0.1,
            ChartColors = new() { H("1565C0"), H("00A86B"), H("FF7A00"), H("E53935"), H("8E24AA"), H("00ACC1") } },
        new() { Id = "playful", Name = "Playful", Category = "Playful", Description = "Sunny colours, rounded shapes and circular photos.",
            Background = H("FFF7D6"), Surface = H("FFFFFF"), Primary = H("FF5A5F"), Secondary = H("2EC4B6"), Accent = H("3A86FF"), Text = H("2B2D42"), MutedText = H("5C5F7A"),
            FeatureBackground = H("D2383E"), FeatureText = H("FFFFFF"), HeadingFont = "Trebuchet MS", BodyFont = "Trebuchet MS", TitleSize = 52, HeadingSize = 36, BodySize = 22,
            TitleStyle = TitleStyle.Centered, Decor = DecorStyle.Blobs, Images = ImageTreatment.Circle, Corner = 0.3 },
        new() { Id = "academic", Name = "Academic", Category = "Academic", Description = "Restrained, structured, with source references and clear diagrams.",
            Background = H("FFFFFF"), Surface = H("F3F5F8"), Primary = H("1F3A60"), Secondary = H("8B1E3F"), Accent = H("4A7C59"), Text = H("1A1A1A"), MutedText = H("595959"),
            FeatureBackground = H("1F3A60"), FeatureText = H("FFFFFF"), HeadingFont = "Cambria", BodyFont = "Calibri", TitleSize = 40, HeadingSize = 30, BodySize = 19,
            TitleStyle = TitleStyle.LeftLarge, Decor = DecorStyle.Frame, Images = ImageTreatment.Framed, Corner = 0, CardShadows = false },
    };

    public static DesignSpec Get(string id) => All.FirstOrDefault(t => t.Id == id) ?? All[0];

    public static IEnumerable<string> Categories => All.Select(t => t.Category).Distinct();

    /// <summary>Fonts offered for custom designs (installed with Windows 10/11 or Office).</summary>
    public static readonly string[] SafeFonts =
    {
        "Segoe UI", "Segoe UI Light", "Segoe UI Semibold", "Bahnschrift", "Bahnschrift SemiBold", "Calibri", "Calibri Light", "Cambria", "Candara", "Constantia",
        "Corbel", "Georgia", "Trebuchet MS", "Franklin Gothic Medium", "Verdana", "Tahoma", "Palatino Linotype", "Sitka Text", "Arial", "Times New Roman", "Gill Sans MT", "Century Gothic",
    };

    // ---- adjustments ("make more colourful / minimal / professional / playful") ----

    public static DesignSpec MoreColourful(DesignSpec d) => d with
    {
        Name = d.Name + " (vivid)", Decor = d.Decor == DecorStyle.None ? DecorStyle.Blobs : d.Decor, BackgroundStyle = BackgroundStyle.Gradient,
        Primary = Saturate(d.Primary), Secondary = Saturate(d.Secondary), Accent = Saturate(d.Accent), FeatureBackground = Saturate(d.Primary),
    };
    public static DesignSpec MoreMinimal(DesignSpec d) => d with { Name = d.Name + " (minimal)", Decor = DecorStyle.None, BackgroundStyle = BackgroundStyle.Solid, CardShadows = false, Corner = Math.Min(d.Corner, 0.05) };
    public static DesignSpec MoreProfessional(DesignSpec d) => d with { Name = d.Name + " (professional)", HeadingFont = "Segoe UI Semibold", BodyFont = "Segoe UI", Decor = DecorStyle.Bars, Corner = 0.04, Images = ImageTreatment.Framed };
    public static DesignSpec MorePlayful(DesignSpec d) => d with { Name = d.Name + " (playful)", HeadingFont = "Trebuchet MS", Decor = DecorStyle.Blobs, Corner = 0.3, Images = ImageTreatment.Circle, TitleStyle = TitleStyle.Centered };

    private static Rgb Saturate(Rgb c)
    {
        double avg = (c.R + c.G + c.B) / 3.0;
        byte S(byte v) => (byte)Math.Clamp(avg + (v - avg) * 1.35, 0, 255);
        return new Rgb(S(c.R), S(c.G), S(c.B));
    }
}
