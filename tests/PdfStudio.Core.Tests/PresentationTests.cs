using PdfStudio.Core.AI;
using PdfStudio.Core.Presentation;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

public class PresentationTests
{
    private readonly ITestOutputHelper _out;
    public PresentationTests(ITestOutputHelper o) => _out = o;

    internal static List<SlideContent> SampleDeck()
    {
        var photo = File.ReadAllBytes(Fixtures.Path("source/photo.jpg"));
        return new()
        {
            new() { Layout = SlideLayouts.Title, Title = "Forest School Club", Subtitle = "Outdoor learning for EY/KS1 — training for staff", Image = photo, ImagePixelWidth = 1200, ImagePixelHeight = 800, Notes = "Welcome everyone." },
            new() { Layout = SlideLayouts.Agenda, Title = "Today", Bullets = { "Why outdoor play matters", "Six activities to try", "Running a safe session", "Assessment and next steps" } },
            new() { Layout = SlideLayouts.Bullets, Title = "Why outdoor play matters", Bullets = { "Builds language through collaborative role play", "Develops gross and fine motor skills", "Encourages resilience and risk awareness" } },
            new() { Layout = SlideLayouts.ImageRight, Title = "Mud kitchen cooking", Bullets = { "Pots, pans, water and natural materials", "Children invent recipes and run pretend cafés", "Adults extend vocabulary: “What are you making?”" }, Image = photo, ImagePixelWidth = 1200, ImagePixelHeight = 800 },
            new() { Layout = SlideLayouts.Process, Title = "Running a session", Steps = { new() { Label = "Prepare", Title = "Check the area", Text = "Walk the site and remove hazards." }, new() { Label = "Introduce", Title = "Set the scene", Text = "Short, exciting intro." }, new() { Label = "Explore", Title = "Step back", Text = "Observe rather than lead." }, new() { Label = "Reflect", Title = "Share", Text = "What did you make today?" } } },
            new() { Layout = SlideLayouts.Timeline, Title = "A term of forest school", Steps = { new() { Label = "Week 1", Title = "Shelters" }, new() { Label = "Week 3", Title = "Mini-beasts" }, new() { Label = "Week 5", Title = "Bug hotel" }, new() { Label = "Week 7", Title = "Fairy houses" }, new() { Label = "Week 9", Title = "Celebration" } } },
            new() { Layout = SlideLayouts.Stats, Title = "Impact last year", Stats = { new() { Value = "92%", Label = "attendance on forest days" }, new() { Value = "48", Label = "sessions delivered" }, new() { Value = "6", Label = "new activities" } } },
            new() { Layout = SlideLayouts.Chart, Title = "Sessions per term", Chart = new ChartContent { Kind = ChartKind.Column, Categories = { "Autumn", "Spring", "Summer" }, Series = { new ChartSeries("Sessions", new() { 14, 16, 18 }) }, Takeaway = "Steady growth each term" }, Bullets = { "Summer adds two weekly slots" } },
            new() { Layout = SlideLayouts.Comparison, Title = "EYFS and KS1 approaches", Columns = { new() { Heading = "EYFS", Points = { "Free exploration", "Sensory focus", "Short sessions" } }, new() { Heading = "KS1", Points = { "Guided challenges", "Recording findings", "Longer projects" } } } },
            new() { Layout = SlideLayouts.Quote, Quote = "Step back and observe rather than lead — the children will surprise you.", Attribution = "Forest school handbook" },
            new() { Layout = SlideLayouts.Table, Title = "Equipment checklist", Table = { new() { "Item", "Quantity", "Owner" }, new() { "Old pots and pans", "10", "Class teacher" }, new() { "Magnifying glasses", "15", "TA" }, new() { "Tarps", "4", "Site team" } } },
            new() { Layout = SlideLayouts.Conclusion, Title = "Key takeaways", Bullets = { "Keep it simple and child-led", "Safety walk before every session", "Extend language, don't direct play" } },
        };
    }

    [Fact]
    public void Templates_compose_render_validate_and_export()
    {
        var content = SampleDeck();
        foreach (var id in new[] { "minimal-modern", "education-bright", "editorial-elegant", "dark-contemporary", "corporate-navy", "playful" })
        {
            var design = TemplateLibrary.Get(id);
            var composer = new SlideComposer(design);
            var scenes = content.Select((c, i) => composer.Compose(c, i + 1, content.Count)).ToList();
            var issues = DeckValidator.Validate(scenes, notesRequested: false);
            foreach (var i in issues.Where(i => i.Severity != IssueSeverity.Info)) _out.WriteLine($"{id} slide {i.Slide}: {i.Severity} {i.Message}");
            Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
            // Contact sheet of previews.
            int tw = 480, th = 270;
            using var sheet = new SKBitmap(tw * 4, th * 3);
            using (var c = new SKCanvas(sheet))
                for (int k = 0; k < scenes.Count; k++)
                    using (var b = SlideRenderer.Render(scenes[k], tw)) c.DrawBitmap(b, (k % 4) * tw, (k / 4) * th);
            File.WriteAllBytes(Fixtures.Temp($"deck_{id}.png"), SKImage.FromBitmap(sheet).Encode(SKEncodedImageFormat.Png, 90).ToArray());
            var path = Fixtures.Temp($"deck_{id}.pptx");
            PptxWriter.Write(scenes, path, design.ToTheme(), "Forest School Club");
            Assert.Empty(DeckValidator.ValidatePackage(path));
        }
    }

    [Fact]
    public void Model_catalog_filters_legacy_and_non_chat_models()
    {
        var ids = new[] { "gpt-5.5", "gpt-5.5-mini", "gpt-5.5-nano", "gpt-5.5-pro", "gpt-5.5-2026-04-01", "gpt-5", "gpt-5-mini", "gpt-5.1", "gpt-5.2", "gpt-4o", "gpt-4.1",
            "o3", "o4-mini", "gpt-realtime", "gpt-4o-transcribe", "text-embedding-3-large", "gpt-image-2", "gpt-image-1.5", "gpt-5.5-chat-latest", "gpt-5.3-codex", "omni-moderation-latest", "gpt-6-mini" };
        var models = ModelCatalog.Classify(ids);
        foreach (var m in models) _out.WriteLine(m.Display);
        var names = models.Select(m => m.Id).ToList();
        Assert.Contains("gpt-5.5", names);
        Assert.Contains("gpt-6-mini", names);
        Assert.Contains("gpt-5.2", names);
        foreach (var bad in new[] { "gpt-5", "gpt-5-mini", "gpt-5.1", "gpt-4o", "gpt-4.1", "o3", "o4-mini", "gpt-realtime", "text-embedding-3-large", "gpt-image-2", "gpt-5.5-chat-latest", "gpt-5.3-codex", "gpt-5.5-2026-04-01" })
            Assert.DoesNotContain(bad, names);
        Assert.Equal(ModelTier.FastEconomical, models.Single(m => m.Id == "gpt-5.5-nano").Tier);
        Assert.Equal(ModelTier.MaximumCapability, models.Single(m => m.Id == "gpt-5.5-pro").Tier);
        Assert.Equal(new[] { "gpt-image-2" }, ModelCatalog.ImageModels(ids));
        Assert.Equal("gpt-6-mini", ModelCatalog.Pick(models, ModelTier.Balanced));
    }

    [Fact]
    public void Retrieval_finds_relevant_pages_and_page_references()
    {
        var idx = DocumentIndex.FromTexts(new[]
        {
            "Introduction to the school year and term dates.",
            "Attendance must be recorded every Wednesday in the register. Absences are followed up.",
            "Equipment: pots, pans, tarps and magnifying glasses.",
            "Safeguarding procedures and contacts.",
        });
        var hits = idx.Search("How is attendance recorded?");
        Assert.Equal(1, hits[0].chunk.Page);
        var p = idx.Search("what does page 3 say", 3);
        Assert.Contains(p, h => h.chunk.Page == 2);
        Assert.Contains("excerpt page=\"2\"", DocumentIndex.FormatExcerpts(hits.Select(h => h.chunk)));
    }

    [Fact]
    public void Api_errors_map_to_friendly_kinds_and_body_has_privacy_flags()
    {
        Assert.Equal(AiErrorKind.InvalidKey, OpenAiClient.MapError(401, "{\"error\":{\"message\":\"bad key\"}}").Kind);
        Assert.Equal(AiErrorKind.InsufficientCredit, OpenAiClient.MapError(429, "{\"error\":{\"code\":\"insufficient_quota\",\"message\":\"x\"}}").Kind);
        Assert.Equal(AiErrorKind.RateLimited, OpenAiClient.MapError(429, "{\"error\":{\"message\":\"slow down\"}}").Kind);
        Assert.Equal(AiErrorKind.ModelUnavailable, OpenAiClient.MapError(404, "{\"error\":{\"code\":\"model_not_found\",\"message\":\"x\"}}").Kind);
        Assert.Equal(AiErrorKind.UnsupportedParameter, OpenAiClient.MapError(400, "{\"error\":{\"code\":\"unsupported_parameter\",\"param\":\"reasoning.effort\",\"message\":\"x\"}}").Kind);
        var body = OpenAiClient.BuildBody(new AiRequest { Model = "gpt-5.5", Input = new[] { AiMessage.User("hi") }, ReasoningEffort = "low" }, true);
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.Equal("low", body["reasoning"]!["effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task Streaming_client_parses_sse_and_usage()
    {
        var sse = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"Hel\"}\n\n" +
                  "data: {\"type\":\"response.output_text.delta\",\"delta\":\"lo [p. 2]\"}\n\n" +
                  "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r1\",\"model\":\"gpt-5.5\",\"usage\":{\"input_tokens\":120,\"output_tokens\":7,\"output_tokens_details\":{\"reasoning_tokens\":3}}}}\n\n";
        using var client = new OpenAiClient(() => "sk-test", new StubHandler(sse));
        var deltas = new List<string>();
        var r = await client.StreamAsync(new AiRequest { Model = "gpt-5.5", Input = new[] { AiMessage.User("q") } }, deltas.Add);
        Assert.Equal("Hello [p. 2]", r.Text);
        Assert.Equal(2, deltas.Count);
        Assert.Equal(120, r.Usage.InputTokens);
        Assert.Equal(3, r.Usage.ReasoningTokens);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _body;
        public StubHandler(string body) => _body = body;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(_body) });
        }
    }
}

public class TemplateImportTests
{
    [Fact]
    public void Imported_template_keeps_theme_and_layouts_and_validates()
    {
        // A "branded template": LibreOffice-made pptx with real master layouts.
        // A real branded template: LibreOffice's "Forestbird" theme saved as .pptx (masters, layouts, background art).
        var tpl = Fixtures.Path("template_forestbird.pptx");
        if (!File.Exists(tpl))
        {
            // Our own deck is a valid template too (theme + layout), used when LibreOffice isn't available.
            var design = TemplateLibrary.Get("corporate-navy");
            PptxWriter.Write(new[] { new SlideComposer(design).Compose(new SlideContent { Layout = SlideLayouts.Title, Title = "Template" }, 1, 1) }, tpl, design.ToTheme());
        }
        var t = TemplateImporter.Read(tpl);
        Assert.NotEmpty(t.Layouts);
        var deck = PresentationTests.SampleDeck().Take(5).ToList();
        deck[0].Notes = "Hello";
        var outPath = Fixtures.Temp("from_template.pptx");
        TemplateDeckWriter.Write(t, deck, outPath, new PresentationOptions());
        Assert.Empty(DeckValidator.ValidatePackage(outPath));
        using var p = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(outPath, false);
        Assert.Equal(5, p.PresentationPart!.SlideParts.Count());
    }

    [Fact]
    public void Ai_slide_json_is_parsed_and_repaired()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse("""
            {"layout":"chart","title":"Growth","subtitle":"","bullets":[],"columns":[],"steps":[],"stats":[],
             "chart":{"kind":"none","categories":[],"series":[],"takeaway":""},"table":[],"quote":"","attribution":"","imageIdea":"","notes":"n","sourcePages":[3]}
            """)!;
        var s = PresentationGenerator.ParseSlide(json);
        Assert.Equal(SlideLayouts.Bullets, s.Layout); // chart without data falls back
        Assert.Equal(new[] { 3 }, s.SourcePages);
    }
}
