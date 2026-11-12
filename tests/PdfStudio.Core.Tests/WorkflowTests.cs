using System.Security.Cryptography;
using DocumentFormat.OpenXml.Packaging;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Tools;
using PdfStudio.Core.Workflows;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace PdfStudio.Core.Tests;

public class WorkflowTests
{
    private readonly ITestOutputHelper _out;
    public WorkflowTests(ITestOutputHelper o) => _out = o;

    private static string Folder(string name)
    {
        var f = Fixtures.Temp(name);
        if (Directory.Exists(f)) Directory.Delete(f, true);
        Directory.CreateDirectory(f);
        return f;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private void Dump(WorkflowRunResult r)
    {
        foreach (var s in r.Steps) _out.WriteLine($"{s.Index + 1}. {s.Title}: {s.Status} — {s.Message} ({s.Duration.TotalMilliseconds:0} ms)");
        foreach (var o in r.Outputs) _out.WriteLine("→ " + o);
    }

    [Fact]
    public async Task Prepare_for_email_runs_steps_in_order_and_never_touches_the_originals()
    {
        var a = Fixtures.Path("reportlab.pdf"); var b = Fixtures.Path("word_export.pdf");
        string ha = Hash(a), hb = Hash(b);
        var wf = WorkflowTemplates.BuiltIn.First(w => w.Id == "builtin-email").Clone("Email test");
        wf.Steps.First(s => s.Type == "remove-pages").Options["pages"] = "last";
        var dest = Folder("wf-email");
        var progress = new List<WorkflowProgress>();
        var r = await WorkflowRunner.RunAsync(wf, new[] { a, b }, new WorkflowContext { DefaultOutputFolder = dest, Progress = new SyncProgress<WorkflowProgress>(progress.Add) });
        Dump(r);
        Assert.True(r.Succeeded);
        Assert.Equal(new[] { "Merge PDFs", "Remove pages", "Add page numbers", "Compress", "Save results" }, r.Steps.Select(s => s.Title));
        // Progress events arrive in step order.
        var order = progress.Select(p => p.StepIndex).ToList();
        Assert.Equal(order.OrderBy(x => x), order);
        var output = Assert.Single(r.Outputs);
        Assert.Equal("Combined.pdf", Path.GetFileName(output));
        using (var d = PdfDocument.Open(output))
        {
            Assert.Equal(3 + 2 - 1, d.PageCount);
            Assert.Contains("Page 1 of 4", d.GetPageText(0));
            Assert.Contains("Page 4 of 4", d.GetPageText(3));
        }
        Assert.Equal(ha, Hash(a)); Assert.Equal(hb, Hash(b));
        Assert.Single(Directory.GetFiles(dest)); // nothing else left behind

        // Running again never overwrites.
        var r2 = await WorkflowRunner.RunAsync(wf, new[] { a, b }, new WorkflowContext { DefaultOutputFolder = dest });
        Assert.Equal("Combined (2).pdf", Path.GetFileName(Assert.Single(r2.Outputs)));
    }

    [Fact]
    public async Task Step_order_matters_and_is_respected()
    {
        var src = Fixtures.Path("reportlab.pdf");
        // Extract page 2 THEN number it: the single page is numbered 1.
        var wf = new WorkflowDefinition { Name = "Order", Steps = { new("keep-pages", ("pages", "2")), new("page-numbers", ("format", "N{n}")), new("save") } };
        var r = await WorkflowRunner.RunAsync(wf, new[] { src }, new WorkflowContext { DefaultOutputFolder = Folder("wf-order1") });
        Dump(r);
        using (var d = PdfDocument.Open(Assert.Single(r.Outputs))) { Assert.Equal(1, d.PageCount); Assert.Contains("N1", d.GetPageText(0)); }
        // Number THEN extract page 2: it keeps its number 2.
        var wf2 = new WorkflowDefinition { Name = "Order2", Steps = { new("page-numbers", ("format", "N{n}")), new("keep-pages", ("pages", "2")), new("save") } };
        var r2 = await WorkflowRunner.RunAsync(wf2, new[] { src }, new WorkflowContext { DefaultOutputFolder = Folder("wf-order2") });
        using (var d = PdfDocument.Open(Assert.Single(r2.Outputs))) Assert.Contains("N2", d.GetPageText(0));
    }

    [Fact]
    public async Task A_failing_step_stops_the_run_and_writes_nothing()
    {
        var dest = Folder("wf-fail");
        var wf = new WorkflowDefinition { Name = "Fails", Steps = { new("compress"), new("protect"), new("page-numbers"), new("save") } }; // protect has no password
        var r = await WorkflowRunner.RunAsync(wf, new[] { Fixtures.Path("reportlab.pdf") }, new WorkflowContext { DefaultOutputFolder = dest });
        Dump(r);
        Assert.False(r.Succeeded);
        Assert.Equal(StepStatus.Done, r.Steps[0].Status);
        Assert.Equal(StepStatus.Failed, r.Steps[1].Status);
        Assert.Contains("password", r.Error);
        Assert.Equal(StepStatus.Pending, r.Steps[2].Status);
        Assert.Empty(r.Outputs);
        Assert.Empty(Directory.GetFiles(dest));
        Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "pdfstudio-workflow-*"), d => Directory.GetCreationTimeUtc(d) > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task Cancellation_writes_nothing()
    {
        var dest = Folder("wf-cancel");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = await WorkflowRunner.RunAsync(WorkflowTemplates.BuiltIn[0], new[] { Fixtures.Path("reportlab.pdf") }, new WorkflowContext { DefaultOutputFolder = dest, Token = cts.Token });
        Assert.True(r.Cancelled);
        Assert.Empty(Directory.GetFiles(dest));
    }

    [Fact]
    public async Task Batch_conversion_produces_one_editable_word_file_per_input_and_zip_option()
    {
        var dest = Folder("wf-batch");
        var wf = WorkflowTemplates.BuiltIn.First(w => w.Id == "builtin-scans-word").Clone();
        var r = await WorkflowRunner.RunAsync(wf, new[] { Fixtures.Path("reportlab.pdf"), Fixtures.Path("word_export.pdf") }, new WorkflowContext { DefaultOutputFolder = dest, Ocr = OcrEngines.Default() });
        Dump(r);
        Assert.True(r.Succeeded);
        Assert.Equal(2, r.Outputs.Count);
        foreach (var o in r.Outputs)
        {
            using var w = WordprocessingDocument.Open(o, false);
            Assert.True(w.MainDocumentPart!.Document.Body!.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>().Count() > 3, "real paragraphs, not a picture");
        }
        wf.Steps[^1].Options["zip"] = "true";
        var r2 = await WorkflowRunner.RunAsync(wf, new[] { Fixtures.Path("reportlab.pdf"), Fixtures.Path("word_export.pdf") }, new WorkflowContext { DefaultOutputFolder = Folder("wf-batch-zip"), Ocr = OcrEngines.Default() });
        Assert.EndsWith(".zip", Assert.Single(r2.Outputs));
    }

    [Fact]
    public async Task Scans_to_searchable_pdf_combines_images_runs_ocr_and_compresses()
    {
        var engine = OcrEngines.Default();
        Assert.True(engine != null, "Tesseract must be installed for this test");
        // Two "phone photos" of printed pages.
        var imgs = new List<string>();
        using (var d = PdfDocument.Open(Fixtures.Path("reportlab.pdf")))
            for (int p = 0; p < 2; p++)
            {
                using var bmp = PageOcr.RenderToBitmap(d, p, 200 / 72.0, default);
                var path = Fixtures.Temp($"phone-{p}.jpg");
                File.WriteAllBytes(path, Editing.ImageEditor.Encode(bmp, SKEncodedImageFormat.Jpeg, 85));
                imgs.Add(path);
            }
        var wf = WorkflowTemplates.BuiltIn.First(w => w.Id == "builtin-searchable");
        var r = await WorkflowRunner.RunAsync(wf, imgs, new WorkflowContext { DefaultOutputFolder = Folder("wf-scan"), Ocr = engine });
        Dump(r);
        Assert.True(r.Succeeded);
        using var outDoc = PdfDocument.Open(Assert.Single(r.Outputs));
        Assert.Equal(2, outDoc.PageCount);
        Assert.True(SearchableLayer.PageHasText(outDoc, 0));
        Assert.True(outDoc.Search(0, "the").Count > 0, "recognised text is searchable");
    }

    [Fact]
    public async Task Missing_ocr_engine_is_reported_clearly()
    {
        var wf = new WorkflowDefinition { Steps = { new("ocr"), new("save") } };
        var r = await WorkflowRunner.RunAsync(wf, new[] { Fixtures.Path("reportlab.pdf") }, new WorkflowContext { DefaultOutputFolder = Folder("wf-noocr"), Ocr = null });
        Assert.Contains("OCR", r.Error);
    }

    [Fact]
    public void Store_saves_duplicates_renames_deletes_and_protects_builtins()
    {
        var path = Fixtures.Temp("workflows.json");
        if (File.Exists(path)) File.Delete(path);
        var store = new WorkflowStore(path);
        Assert.Throws<InvalidOperationException>(() => store.Save(WorkflowTemplates.BuiltIn[0]));
        var copy = store.Duplicate(WorkflowTemplates.BuiltIn[0]);
        Assert.False(copy.BuiltIn);
        copy.Name = "Renamed";
        copy.Steps.Add(WorkflowSteps.Create("pdfa"));
        store.Save(copy);
        var reloaded = new WorkflowStore(path);
        var w = Assert.Single(reloaded.User);
        Assert.Equal("Renamed", w.Name);
        Assert.Equal("pdfa", w.Steps[^1].Type);
        Assert.Equal("PDF/A-2b", w.Steps[^1].Get("level"));
        reloaded.Delete(w.Id);
        Assert.Empty(new WorkflowStore(path).User);
        // Every step type referenced by the templates exists.
        foreach (var t in WorkflowTemplates.BuiltIn) foreach (var s in t.Steps) Assert.NotNull(WorkflowSteps.Find(s.Type));
    }

    private sealed class SyncProgress<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }
}
