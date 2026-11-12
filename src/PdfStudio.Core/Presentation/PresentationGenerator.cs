using System.Text;
using System.Text.Json.Nodes;
using PdfStudio.Core.AI;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Tools;
using SkiaSharp;

namespace PdfStudio.Core.Presentation;

public enum ImageMode { None, SourceImages, AiImages, Both, Recommend }
public enum NotesMode { None, Brief, Detailed, FullScript }
public enum StructureMode { FollowOriginal, SummariseAndReorganise, SelectedSections, Custom }
public enum ReferenceMode { None, SourcePageReferences, FinalReferencesSlide, SpeakerNoteReferences }

public sealed record PresentationOptions
{
    public string Purpose { get; init; } = "Training presentation";
    public string? Description { get; init; }
    public string Audience { get; init; } = "General audience";
    public int SlideCount { get; init; } = 10;
    public string TextDensity { get; init; } = "Balanced"; // Minimal | Balanced | Detailed
    public string Tone { get; init; } = "Professional";
    public bool Widescreen { get; init; } = true;
    public NotesMode Notes { get; init; } = NotesMode.Brief;
    public StructureMode Structure { get; init; } = StructureMode.SummariseAndReorganise;
    public IReadOnlyList<int>? SelectedPages { get; init; }
    public string? CustomInstructions { get; init; }
    public ReferenceMode References { get; init; } = ReferenceMode.SourcePageReferences;
    public ImageMode Images { get; init; } = ImageMode.SourceImages;
    public string ImageStyle { get; init; } = "Flat vector illustration";
    public string ImageQuality { get; init; } = "medium";
    public int MaxAiImages { get; init; } = 4;
    public double Width => Widescreen ? 960 : 720;
    public double Height => 540;
}

/// <summary>
/// AI deck generation in steps the user controls: outline (editable) → slide content → design → images → compose →
/// validate. The model writes structured content (JSON schema) and design tokens only; this engine lays the slides
/// out and writes a native, editable .pptx. Source images never leave the machine; AI image prompts are generic
/// descriptions, never document text or source images.
/// </summary>
public sealed class PresentationGenerator
{
    private readonly OpenAiClient _client;
    private readonly UsageLedger _ledger;
    public string Model { get; set; } = "";
    public string? ReasoningEffort { get; set; }
    public string? ImageModel { get; set; }
    public IReadOnlyList<ModelEntry> Models { get; set; } = Array.Empty<ModelEntry>();
    public int SinglePassChars { get; set; } = 200_000;

    public PresentationGenerator(OpenAiClient client, UsageLedger ledger) { _client = client; _ledger = ledger; }

    private void Record(string op, AiUsage u) => _ledger.Add(Model, op, u, ModelCatalog.EstimateCost(ModelCatalog.Find(Models, Model), u.InputTokens, u.OutputTokens));

    private string Effort() => ReasoningEffort ?? "medium";

    private AiRequest Req(string instructions, string user, JsonObject schema, string name) => new()
    {
        Model = Model, Instructions = CopilotService.Guardrails + "\n" + instructions, Input = new[] { AiMessage.User(user) },
        JsonSchema = schema, SchemaName = name,
        ReasoningEffort = ModelCatalog.Find(Models, Model)?.SupportsReasoning == true ? Effort() : null,
    };

    private static string DensityRule(string d) => d switch
    {
        "Minimal" => "At most 3 bullets per slide, each at most 8 words. Favour visuals, big numbers and short phrases.",
        "Detailed" => "At most 6 bullets per slide, each at most 22 words.",
        _ => "At most 5 bullets per slide, each at most 14 words.",
    };

    private static string NotesRule(NotesMode n) => n switch
    {
        NotesMode.None => "Leave notes empty.",
        NotesMode.Brief => "Notes: 2–3 sentences of speaker prompts.",
        NotesMode.Detailed => "Notes: a detailed paragraph (80–150 words) the speaker can use.",
        _ => "Notes: a full word-for-word script for the slide (150–250 words), natural spoken style.",
    };

    // ------------------------------------------------------------------ source text

    /// <summary>The document content the outline is built from; long documents are condensed in parts first (complete coverage).</summary>
    public async Task<string> SourceTextAsync(DocumentIndex index, PresentationOptions o, IProgress<string>? progress, CancellationToken ct)
    {
        var pages = (o.Structure == StructureMode.SelectedSections && o.SelectedPages is { Count: > 0 } ? o.SelectedPages : Enumerable.Range(0, index.PageTexts.Count)).ToList();
        long chars = pages.Sum(p => (long)index.PageTexts[p].Length);
        if (chars <= SinglePassChars) return string.Concat(pages.Select(p => $"<page number=\"{p + 1}\">\n{index.PageTexts[p]}\n</page>\n"));
        var notes = new StringBuilder();
        var batches = index.Batches(60_000, pages);
        int k = 0;
        foreach (var (first, last, text) in batches)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Reading the document ({++k} of {batches.Count})");
            var r = await _client.StreamAsync(new AiRequest
            {
                Model = Model, Instructions = CopilotService.Guardrails,
                Input = new[] { AiMessage.User(text + $"\n\nMake detailed notes of pages {first + 1}–{last + 1} for building a presentation: key ideas, facts, figures (exact), lists, processes, dates, and anything chartable. Keep page citations like [p. N].") },
            }, null, ct).ConfigureAwait(false);
            Record("Presentation: read", r.Usage);
            notes.Append($"<notes pages=\"{first + 1}-{last + 1}\">\n{r.Text}\n</notes>\n");
        }
        return notes.ToString();
    }

    // ------------------------------------------------------------------ outline

    private static JsonObject Str() => new() { ["type"] = "string" };
    private static JsonObject Arr(JsonObject items) => new() { ["type"] = "array", ["items"] = items };
    private static JsonObject Obj(params (string name, JsonObject schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s;
        return new JsonObject { ["type"] = "object", ["properties"] = p, ["required"] = new JsonArray(props.Select(x => (JsonNode)x.name).ToArray()), ["additionalProperties"] = false };
    }
    private static JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
    private static JsonObject Int() => new() { ["type"] = "integer" };
    private static JsonObject Num() => new() { ["type"] = "number" };

    public async Task<DeckOutline> OutlineAsync(string source, PresentationOptions o, CancellationToken ct = default)
    {
        var schema = Obj(("title", Str()), ("subtitle", Str()), ("slides", Arr(Obj(("title", Str()), ("keyPoints", Arr(Str())), ("layout", Enum(SlideLayouts.All)), ("visual", Str()), ("sourcePages", Arr(Int()))))));
        var instr = $"""
            You are designing a presentation from a document. Create an outline of exactly {o.SlideCount} slides.
            Purpose: {o.Purpose}. {o.Description}
            Audience: {o.Audience} — adapt language, complexity and tone accordingly. Tone: {o.Tone}.
            Structure: {o.Structure switch { StructureMode.FollowOriginal => "follow the document's own order and sections", StructureMode.SelectedSections => "cover only the provided pages", StructureMode.Custom => o.CustomInstructions, _ => "summarise and reorganise into the clearest story" }}.
            Slide 1 must use layout "title". Use "section" dividers only for long decks. End with "conclusion" (and "references" if requested: {(o.References == ReferenceMode.FinalReferencesSlide ? "yes" : "no")}).
            Choose layouts by content: chronology → timeline; steps → process; numbers → stats or chart (only with real figures from the document); comparisons → comparison or two-column; tabular data → table; memorable statement → quote; topic introduction → image-left/image-right/full-image; several parallel ideas → three-columns or bullets.
            Vary layouts; never use the same layout more than three times in a row. {DensityRule(o.TextDensity)}
            "visual" describes the ideal picture/diagram for the slide (or "none"). "sourcePages" lists the document pages each slide draws on.
            Use only facts present in the document; never invent statistics.
            {(string.IsNullOrWhiteSpace(o.CustomInstructions) ? "" : "Additional instructions from the user: " + o.CustomInstructions)}
            """;
        var (json, usage) = await _client.JsonAsync(Req(instr, source, schema, "outline"), ct).ConfigureAwait(false);
        Record("Presentation: outline", usage);
        var outline = new DeckOutline { Title = json["title"]?.GetValue<string>() ?? "", Subtitle = json["subtitle"]?.GetValue<string>() ?? "" };
        int n = 1;
        foreach (var s in json["slides"]!.AsArray())
            outline.Slides.Add(new OutlineSlide
            {
                Number = n++, Title = s!["title"]!.GetValue<string>(), KeyPoints = s["keyPoints"]!.AsArray().Select(x => x!.GetValue<string>()).ToList(),
                Layout = s["layout"]!.GetValue<string>(), Visual = s["visual"]!.GetValue<string>(), SourcePages = s["sourcePages"]!.AsArray().Select(x => x!.GetValue<int>()).ToList(),
            });
        return outline;
    }

    // ------------------------------------------------------------------ slide content

    private static JsonObject SlideSchema() => Obj(
        ("layout", Enum(SlideLayouts.All)), ("title", Str()), ("subtitle", Str()), ("bullets", Arr(Str())),
        ("columns", Arr(Obj(("heading", Str()), ("points", Arr(Str()))))),
        ("steps", Arr(Obj(("label", Str()), ("title", Str()), ("text", Str())))),
        ("stats", Arr(Obj(("value", Str()), ("label", Str())))),
        ("chart", Obj(("kind", Enum(new[] { "column", "bar", "line", "pie", "doughnut", "none" })), ("categories", Arr(Str())), ("series", Arr(Obj(("name", Str()), ("values", Arr(Num()))))), ("takeaway", Str()))),
        ("table", Arr(Arr(Str()))), ("quote", Str()), ("attribution", Str()), ("imageIdea", Str()), ("notes", Str()), ("sourcePages", Arr(Int())));

    public async Task<List<SlideContent>> ContentAsync(DeckOutline outline, DocumentIndex index, PresentationOptions o, IProgress<string>? progress, CancellationToken ct = default)
    {
        var result = new List<SlideContent>();
        var schema = Obj(("slides", Arr(SlideSchema())));
        for (int start = 0; start < outline.Slides.Count; start += 4)
        {
            ct.ThrowIfCancellationRequested();
            var batch = outline.Slides.Skip(start).Take(4).ToList();
            progress?.Report($"Writing slides {start + 1}–{start + batch.Count} of {outline.Slides.Count}");
            var pages = batch.SelectMany(b => b.SourcePages).Select(p => p - 1).Where(p => p >= 0 && p < index.PageTexts.Count).Distinct().OrderBy(p => p).ToList();
            var source = string.Concat(pages.Take(12).Select(p => $"<page number=\"{p + 1}\">\n{index.PageTexts[p]}\n</page>\n"));
            if (source.Length > 90_000) source = source[..90_000];
            var plan = string.Join("\n", batch.Select(b => $"Slide {b.Number} [{b.Layout}] {b.Title}: {string.Join("; ", b.KeyPoints)} (visual: {b.Visual}; pages {string.Join(",", b.SourcePages)})"));
            var instr = $"""
                Write the final content for these presentation slides (deck title: "{outline.Title}"), for {o.Audience}, purpose: {o.Purpose}, tone: {o.Tone}.
                Keep each slide's layout unless the content clearly needs another. Fill only the fields the layout uses; leave the rest empty ("" or []).
                Layout fields: title/section/conclusion → title, subtitle, bullets; bullets/agenda → bullets; two-column/three-columns/comparison → columns;
                timeline/process → steps (label = date/step name); stats → stats (value is the number with unit); chart → chart (+ bullets for insight);
                table → table (first row = headers, max 8 rows × 5 columns); quote → quote, attribution; image-* / full-image → bullets or subtitle + imageIdea.
                {DensityRule(o.TextDensity)} Titles at most 8 words. {NotesRule(o.Notes)}
                {(o.References == ReferenceMode.SpeakerNoteReferences ? "End notes with 'Source: p. N'." : "")}
                Charts and stats must use exact figures from the document only; if there are no figures, use another layout.
                imageIdea: one sentence describing a helpful picture for the slide, without people's names or any confidential details (or "" if none).
                """;
            var (json, usage) = await _client.JsonAsync(Req(instr, source + "\n\nSlides to write:\n" + plan, schema, "slides"), ct).ConfigureAwait(false);
            Record("Presentation: slides", usage);
            foreach (var s in json["slides"]!.AsArray()) result.Add(ParseSlide(s!));
        }
        if (result.Count > 0 && result[0].Layout == SlideLayouts.Title && string.IsNullOrEmpty(result[0].Subtitle)) result[0].Subtitle = outline.Subtitle;
        return result;
    }

    internal static SlideContent ParseSlide(JsonNode s)
    {
        List<string> L(JsonNode? a) => a?.AsArray().Select(x => x!.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new();
        var c = new SlideContent
        {
            Layout = s["layout"]?.GetValue<string>() ?? SlideLayouts.Bullets, Title = s["title"]?.GetValue<string>() ?? "",
            Subtitle = NullIfEmpty(s["subtitle"]?.GetValue<string>()), Bullets = L(s["bullets"]),
            Columns = s["columns"]?.AsArray().Select(x => new ColumnContent { Heading = x!["heading"]!.GetValue<string>(), Points = L(x["points"]) }).ToList() ?? new(),
            Steps = s["steps"]?.AsArray().Select(x => new StepItem { Label = x!["label"]!.GetValue<string>(), Title = x["title"]!.GetValue<string>(), Text = x["text"]!.GetValue<string>() }).ToList() ?? new(),
            Stats = s["stats"]?.AsArray().Select(x => new StatItem { Value = x!["value"]!.GetValue<string>(), Label = x["label"]!.GetValue<string>() }).ToList() ?? new(),
            Table = s["table"]?.AsArray().Select(r => r!.AsArray().Select(x => x!.GetValue<string>()).ToList()).Where(r => r.Count > 0).ToList() ?? new(),
            Quote = NullIfEmpty(s["quote"]?.GetValue<string>()), Attribution = NullIfEmpty(s["attribution"]?.GetValue<string>()),
            ImageIdea = NullIfEmpty(s["imageIdea"]?.GetValue<string>()), Notes = s["notes"]?.GetValue<string>() ?? "",
            SourcePages = s["sourcePages"]?.AsArray().Select(x => x!.GetValue<int>()).ToList() ?? new(),
        };
        var ch = s["chart"];
        var kind = ch?["kind"]?.GetValue<string>();
        if (ch != null && kind is not (null or "none"))
        {
            var categories = L(ch["categories"]);
            var series = ch["series"]!.AsArray().Select(x => new ChartSeries(x!["name"]!.GetValue<string>(), x["values"]!.AsArray().Select(v => v!.GetValue<double>()).ToList())).Where(x => x.Values.Count > 0).ToList();
            if (categories.Count > 0 && series.Count > 0)
                c.Chart = new ChartContent { Kind = kind switch { "bar" => ChartKind.Bar, "line" => ChartKind.Line, "pie" => ChartKind.Pie, "doughnut" => ChartKind.Doughnut, _ => ChartKind.Column }, Categories = categories, Series = series, Takeaway = NullIfEmpty(ch["takeaway"]?.GetValue<string>()) };
        }
        // Repair: a layout without the content it needs falls back to bullets.
        if (c.Layout == SlideLayouts.Chart && c.Chart == null || c.Layout == SlideLayouts.Stats && c.Stats.Count == 0 || c.Layout == SlideLayouts.Table && c.Table.Count < 2
            || c.Layout is SlideLayouts.Timeline or SlideLayouts.Process && c.Steps.Count < 2 && c.Bullets.Count < 2 || c.Layout == SlideLayouts.Quote && c.Quote == null)
            c.Layout = SlideLayouts.Bullets;
        if (c.Layout is SlideLayouts.TwoColumn or SlideLayouts.ThreeColumns or SlideLayouts.Comparison && c.Columns.Count < 2) c.Layout = SlideLayouts.Bullets;
        return c;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public async Task<SlideContent> RegenerateSlideAsync(SlideContent current, DocumentIndex index, PresentationOptions o, string? instruction, CancellationToken ct = default)
    {
        var pages = current.SourcePages.Select(p => p - 1).Where(p => p >= 0 && p < index.PageTexts.Count).Take(6).ToList();
        var source = string.Concat(pages.Select(p => $"<page number=\"{p + 1}\">\n{index.PageTexts[p]}\n</page>\n"));
        var json0 = System.Text.Json.JsonSerializer.Serialize(new { current.Layout, current.Title, current.Bullets, current.Notes });
        var (json, usage) = await _client.JsonAsync(Req(
            $"Rewrite this one slide for {o.Audience} ({o.Tone}). {DensityRule(o.TextDensity)} {NotesRule(o.Notes)} {(string.IsNullOrWhiteSpace(instruction) ? "Make it clearer and more engaging." : "User request: " + instruction)}",
            source + "\n\nCurrent slide:\n" + json0, SlideSchema(), "slide"), ct).ConfigureAwait(false);
        Record("Presentation: regenerate slide", usage);
        var s = ParseSlide(json);
        s.Image = current.Image; s.ImagePixelWidth = current.ImagePixelWidth; s.ImagePixelHeight = current.ImagePixelHeight; s.ImageSource = current.ImageSource;
        return s;
    }

    // ------------------------------------------------------------------ design

    public async Task<DesignSpec> DesignAsync(string description, CancellationToken ct = default)
    {
        var hex = new JsonObject { ["type"] = "string", ["pattern"] = "^#?[0-9A-Fa-f]{6}$" };
        var schema = Obj(("name", Str()), ("background", hex), ("surface", hex), ("primary", hex), ("secondary", hex), ("accent", hex), ("text", hex), ("mutedText", hex),
            ("featureBackground", hex), ("featureText", hex), ("headingFont", Enum(TemplateLibrary.SafeFonts)), ("bodyFont", Enum(TemplateLibrary.SafeFonts)),
            ("headingUppercase", new JsonObject { ["type"] = "boolean" }), ("titleStyle", Enum(System.Enum.GetNames<TitleStyle>())), ("decor", Enum(System.Enum.GetNames<DecorStyle>())),
            ("images", Enum(System.Enum.GetNames<ImageTreatment>())), ("background_style", Enum(System.Enum.GetNames<BackgroundStyle>())), ("corner", Num()), ("cardShadows", new JsonObject { ["type"] = "boolean" }));
        var (j, usage) = await _client.JsonAsync(Req(
            "You are a senior presentation designer. Create a coherent design system for the described style: an accessible palette (text on background ≥ 4.5:1 contrast; featureText on featureBackground ≥ 4.5:1), " +
            "fonts from the allowed list, and composition choices. corner is 0 (square) to 0.3 (very rounded).", "Desired style: " + description, schema, "design"), ct).ConfigureAwait(false);
        Record("Presentation: design", usage);
        Rgb C(string k) => Rgb.Parse(j[k]!.GetValue<string>());
        var d = new DesignSpec
        {
            Id = "ai-" + Guid.NewGuid().ToString("N")[..6], Name = j["name"]!.GetValue<string>(), Category = "AI design", Description = description,
            Background = C("background"), Surface = C("surface"), Primary = C("primary"), Secondary = C("secondary"), Accent = C("accent"), Text = C("text"), MutedText = C("mutedText"),
            FeatureBackground = C("featureBackground"), FeatureText = C("featureText"), HeadingFont = j["headingFont"]!.GetValue<string>(), BodyFont = j["bodyFont"]!.GetValue<string>(),
            HeadingUppercase = j["headingUppercase"]!.GetValue<bool>(), TitleStyle = System.Enum.Parse<TitleStyle>(j["titleStyle"]!.GetValue<string>()),
            Decor = System.Enum.Parse<DecorStyle>(j["decor"]!.GetValue<string>()), Images = System.Enum.Parse<ImageTreatment>(j["images"]!.GetValue<string>()),
            BackgroundStyle = System.Enum.Parse<BackgroundStyle>(j["background_style"]!.GetValue<string>()), Corner = Math.Clamp(j["corner"]!.GetValue<double>(), 0, 0.3), CardShadows = j["cardShadows"]!.GetValue<bool>(),
        };
        return EnsureContrast(d);
    }

    /// <summary>Repairs a palette that would fail WCAG contrast (the model is asked to comply, this guarantees it).</summary>
    public static DesignSpec EnsureContrast(DesignSpec d) => d with
    {
        Text = SlideComposer.Legible(d.Text, d.Background),
        MutedText = SlideComposer.Legible(d.MutedText, d.Background),
        FeatureText = SlideComposer.Legible(d.FeatureText, d.FeatureBackground),
    };

    // ------------------------------------------------------------------ images

    /// <summary>Assigns the best embedded image from each slide's source pages (largest, ≥ 300 px). Purely local.</summary>
    public static int AssignSourceImages(PdfDocument doc, IList<SlideContent> slides, bool onlyImageLayouts = true)
    {
        int assigned = 0;
        var used = new HashSet<ulong>();
        List<EmbeddedImageInfo> all;
        try { all = EmbeddedImageExtractor.Scan(doc, Enumerable.Range(0, doc.PageCount), 300, 200); } catch { return 0; }
        foreach (var s in slides)
        {
            if (s.Image != null) continue;
            if (onlyImageLayouts && !SlideLayouts.UsesImage(s.Layout)) continue;
            var pages = s.SourcePages.Select(p => p - 1).ToHashSet();
            var pick = all.Where(i => pages.Contains(i.Ref.PageIndex) && !used.Contains(i.Ref.Hash) && i.Ref.Extension != ".jp2")
                          .OrderByDescending(i => (long)i.Ref.PixelWidth * i.Ref.PixelHeight).FirstOrDefault();
            if (pick == null) continue;
            var (data, _) = EmbeddedImageExtractor.Extract(doc, pick.Ref);
            s.Image = data; s.ImagePixelWidth = pick.Ref.PixelWidth; s.ImagePixelHeight = pick.Ref.PixelHeight; s.ImageSource = "pdf";
            used.Add(pick.Ref.Hash);
            assigned++;
        }
        return assigned;
    }

    /// <summary>Slides that would benefit from a generated image (image layouts without one, plus the title slide).</summary>
    public static List<int> SlidesWantingImages(IList<SlideContent> slides, int max)
        => slides.Select((s, i) => (s, i)).Where(x => x.s.Image == null && !string.IsNullOrWhiteSpace(x.s.ImageIdea) && SlideLayouts.UsesImage(x.s.Layout) && x.s.Layout != SlideLayouts.Bullets)
                 .Select(x => x.i).Take(max).ToList();

    public static string ImagePrompt(SlideContent s, string style)
        => $"{style}. {s.ImageIdea}. Presentation slide illustration, clean composition with space around the subject, no text, no letters, no logos, no watermarks.";

    public async Task GenerateImageAsync(SlideContent s, string style, string quality, bool widescreen, CancellationToken ct = default)
    {
        if (ImageModel == null) throw new AiException(AiErrorKind.ModelUnavailable, "No image model is available on this account.");
        var size = s.Layout == SlideLayouts.FullImage || s.Layout == SlideLayouts.Title ? (widescreen ? "1536x1024" : "1024x1024") : "1024x1024";
        var (img, usage) = await _client.GenerateImageAsync(ImageModel, ImagePrompt(s, style), size, quality, ct).ConfigureAwait(false);
        _ledger.Add(ImageModel, "Presentation: image", usage, ModelCatalog.Policy.Prices.TryGetValue("image-" + quality, out var p) ? p[0] : null);
        using var codec = SKCodec.Create(new SKMemoryStream(img));
        s.Image = img; s.ImagePixelWidth = codec?.Info.Width ?? 1024; s.ImagePixelHeight = codec?.Info.Height ?? 1024; s.ImageSource = "ai";
    }

    // ------------------------------------------------------------------ compose & export

    public static List<SlideScene> Compose(IList<SlideContent> slides, DesignSpec design, PresentationOptions o, IList<string>? referenceList = null)
    {
        var comp = new SlideComposer(design, o.Width, o.Height);
        var all = slides.ToList();
        if (o.References == ReferenceMode.FinalReferencesSlide && !all.Any(s => s.Layout == SlideLayouts.References))
        {
            var pages = all.SelectMany(s => s.SourcePages).Distinct().OrderBy(p => p).ToList();
            all.Add(new SlideContent { Layout = SlideLayouts.References, Title = "References", References = referenceList?.ToList() ?? new() { $"Source document, pages {PageRange.Format(pages.Select(p => p - 1))}" } });
        }
        return all.Select((s, i) => comp.Compose(s, i + 1, all.Count, o.References == ReferenceMode.SourcePageReferences)).ToList();
    }

    /// <summary>Splits overflowing bullet slides into "(continued)" slides so nothing is crammed below 14 pt.</summary>
    public static List<SlideContent> SplitOverflowing(IList<SlideContent> slides, DesignSpec design, PresentationOptions o)
    {
        var comp = new SlideComposer(design, o.Width, o.Height);
        var result = new List<SlideContent>();
        foreach (var s in slides)
        {
            var scene = comp.Compose(s, 1, 1);
            bool overflow = DeckValidator.Validate(new[] { scene }, false).Any(i => i.Message.Contains("needs") && !i.Message.StartsWith("Title"));
            if (overflow && s.Layout is SlideLayouts.Bullets or SlideLayouts.ImageLeft or SlideLayouts.ImageRight && s.Bullets.Count > 3)
            {
                int half = (s.Bullets.Count + 1) / 2;
                result.Add(Clone(s, s.Bullets.Take(half).ToList(), s.Title));
                result.Add(Clone(s, s.Bullets.Skip(half).ToList(), s.Title + " (continued)"));
            }
            else result.Add(s);
        }
        return result;
    }

    private static SlideContent Clone(SlideContent s, List<string> bullets, string title) => new()
    {
        Layout = s.Layout, Title = title, Subtitle = s.Subtitle, Bullets = bullets, Image = s.Image, ImagePixelWidth = s.ImagePixelWidth, ImagePixelHeight = s.ImagePixelHeight,
        ImageIdea = s.ImageIdea, ImageSource = s.ImageSource, Notes = s.Notes, SourcePages = s.SourcePages,
    };
}
