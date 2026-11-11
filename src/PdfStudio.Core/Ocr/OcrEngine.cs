using System.Diagnostics;
using System.Globalization;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using SkiaSharp;

namespace PdfStudio.Core.Ocr;

/// <summary>A recognised word; box in image pixels, origin top-left.</summary>
public sealed record OcrWord(string Text, float X, float Y, float Width, float Height, float Confidence, int LineId, int BlockId);

public sealed class OcrPageResult
{
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    /// <summary>Pixels per PDF point of the image that was recognised.</summary>
    public double Scale { get; init; }
    /// <summary>Skew in degrees, as the angle of text lines in PDF space (counter-clockwise positive); removed before recognition.</summary>
    public double SkewDegrees { get; init; }
    public List<OcrWord> Words { get; init; } = new();
    public string Engine { get; init; } = "";
    public string Text => string.Join("\n", Words.GroupBy(w => (w.BlockId, w.LineId)).Select(g => string.Join(" ", g.Select(w => w.Text))));
}

public interface IOcrEngine
{
    string Name { get; }
    bool IsAvailable { get; }
    /// <summary>Language tags this engine can recognise (e.g. "en-GB" / "eng").</summary>
    IReadOnlyList<string> Languages { get; }
    Task<OcrPageResult> RecognizeAsync(SKBitmap image, string language, CancellationToken ct);
}

/// <summary>Registry of OCR engines. The Windows app registers Windows.Media.Ocr; Tesseract is used when installed.</summary>
public static class OcrEngines
{
    private static readonly List<IOcrEngine> Engines = new();
    public static void Register(IOcrEngine e) { lock (Engines) if (!Engines.Any(x => x.Name == e.Name)) Engines.Add(e); }
    public static IReadOnlyList<IOcrEngine> Available { get { lock (Engines) return Engines.Where(e => e.IsAvailable).ToList(); } }
    public static IOcrEngine? Default(string? preferred = null)
    {
        lock (Engines)
        {
            if (Engines.All(e => e.Name != TesseractEngine.EngineName)) Engines.Add(new TesseractEngine());
            return Engines.FirstOrDefault(e => e.Name == preferred && e.IsAvailable) ?? Engines.FirstOrDefault(e => e.IsAvailable);
        }
    }
}

/// <summary>Tesseract 4/5 via its command line (TSV output). Loaded only when OCR runs; no resident process.</summary>
public sealed class TesseractEngine : IOcrEngine
{
    public const string EngineName = "Tesseract";
    public string Name => EngineName;
    public static string? ConfiguredPath { get; set; }
    private string? _exe;
    private IReadOnlyList<string>? _langs;

    public string? Executable => _exe ??= Locate();

    private static string? Locate()
    {
        var candidates = new List<string?> { ConfiguredPath };
        string exe = OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract";
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "ocr", exe));
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tesseract-OCR", exe));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Tesseract-OCR", exe));
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (!string.IsNullOrWhiteSpace(dir)) candidates.Add(Path.Combine(dir.Trim(), exe));
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    public bool IsAvailable => Executable != null;

    public IReadOnlyList<string> Languages => _langs ??= ListLanguages();

    private IReadOnlyList<string> ListLanguages()
    {
        if (Executable == null) return Array.Empty<string>();
        try
        {
            var psi = new ProcessStartInfo(Executable, "--list-langs") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            return output.Split('\n').Select(l => l.Trim()).Where(l => l.Length is >= 3 and <= 12 && !l.Contains(' ') && !l.StartsWith("List", StringComparison.Ordinal) && l != "osd").ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    public async Task<OcrPageResult> RecognizeAsync(SKBitmap image, string language, CancellationToken ct)
    {
        if (Executable == null) throw new InvalidOperationException("Tesseract is not installed.");
        var lang = string.IsNullOrWhiteSpace(language) ? "eng" : ToTesseractLanguage(language);
        if (Languages.Count > 0 && !lang.Split('+').All(l => Languages.Contains(l))) lang = Languages.Contains("eng") ? "eng" : Languages[0];
        var tmp = Path.Combine(Path.GetTempPath(), "pdfstudio-ocr-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            using (var data = SKImage.FromBitmap(image).Encode(SKEncodedImageFormat.Png, 100)) await File.WriteAllBytesAsync(tmp, data.ToArray(), ct);
            var psi = new ProcessStartInfo(Executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { tmp, "stdout", "-l", lang, "--psm", "3", "tsv" }) psi.ArgumentList.Add(a);
            psi.Environment["OMP_THREAD_LIMIT"] = "2"; // leave cores for the UI and rendering
            using var p = Process.Start(psi)!;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
            var tsv = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return new OcrPageResult { ImageWidth = image.Width, ImageHeight = image.Height, Words = ParseTsv(tsv), Engine = Name };
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    internal static List<OcrWord> ParseTsv(string tsv)
    {
        var words = new List<OcrWord>();
        foreach (var line in tsv.Split('\n').Skip(1))
        {
            var f = line.TrimEnd('\r').Split('\t');
            if (f.Length < 12 || f[0] != "5") continue;
            var text = f[11].Trim();
            if (text.Length == 0) continue;
            float conf = float.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : -1;
            int block = int.Parse(f[2]), par = int.Parse(f[3]), ln = int.Parse(f[4]);
            words.Add(new OcrWord(text, float.Parse(f[6]), float.Parse(f[7]), float.Parse(f[8]), float.Parse(f[9]), conf,
                block * 10000 + par * 100 + ln, block * 100 + par));
        }
        return words;
    }

    public static string ToTesseractLanguage(string tag) => tag.ToLowerInvariant() switch
    {
        var t when t.StartsWith("en") => "eng", var t when t.StartsWith("fr") => "fra", var t when t.StartsWith("de") => "deu",
        var t when t.StartsWith("es") => "spa", var t when t.StartsWith("it") => "ita", var t when t.StartsWith("pt") => "por",
        var t when t.StartsWith("nl") => "nld", var t when t.StartsWith("pl") => "pol", var t when t.StartsWith("ru") => "rus",
        var t when t.StartsWith("zh") => "chi_sim", var t when t.StartsWith("ja") => "jpn", var t when t.StartsWith("ar") => "ara",
        var t when t.StartsWith("cy") => "cym", var t when t.StartsWith("uk") => "ukr", var t when t.StartsWith("tr") => "tur",
        var t => t,
    };
}

/// <summary>Image clean-up before OCR.</summary>
public static unsafe class OcrPreprocess
{
    /// <summary>
    /// Estimates skew in degrees by maximising the variance of horizontal ink projections over ±max° on a
    /// downscaled binarised copy (cheap: ~1–2 ms per angle at 800 px).
    /// </summary>
    public static double EstimateSkew(SKBitmap src, double maxDegrees = 6, double step = 0.25)
    {
        double s = Math.Min(1, 800.0 / Math.Max(src.Width, src.Height));
        using var small = src.Resize(new SKImageInfo(Math.Max(1, (int)(src.Width * s)), Math.Max(1, (int)(src.Height * s)), SKColorType.Gray8, SKAlphaType.Opaque), new SKSamplingOptions(SKFilterMode.Linear));
        int w = small.Width, h = small.Height;
        byte* px = (byte*)small.GetPixels();
        var ink = new List<(int x, int y)>();
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (px[y * small.RowBytes + x] < 128) ink.Add((x, y));
        if (ink.Count < 50) return 0;
        double best = 0, bestScore = double.MinValue;
        var bins = new int[h * 2 + 2];
        for (double a = -maxDegrees; a <= maxDegrees + 1e-9; a += step)
        {
            Array.Clear(bins);
            double t = Math.Tan(a * Math.PI / 180);
            foreach (var (x, y) in ink)
            {
                int yy = (int)(y + x * t) + h / 2;
                if (yy >= 0 && yy < bins.Length) bins[yy]++;
            }
            double sum = 0, sq = 0;
            foreach (var b in bins) { sum += b; sq += (double)b * b; }
            double score = sq / bins.Length - Math.Pow(sum / bins.Length, 2);
            if (score > bestScore) { bestScore = score; best = a; }
        }
        return Math.Abs(best) < step ? 0 : best;
    }

    public static SKBitmap Rotate(SKBitmap src, double degrees)
    {
        var dst = new SKBitmap(src.Width, src.Height, src.ColorType, src.AlphaType);
        using var c = new SKCanvas(dst);
        c.Clear(SKColors.White);
        c.Translate(src.Width / 2f, src.Height / 2f);
        c.RotateDegrees((float)degrees);
        c.Translate(-src.Width / 2f, -src.Height / 2f);
        c.DrawBitmap(src, 0, 0, new SKPaint { IsAntialias = true });
        return dst;
    }
}

/// <summary>Renders a page and runs OCR with deskew; returns words in image pixels plus the mapping scale.</summary>
public static class PageOcr
{
    public const int DefaultDpi = 300;

    public static async Task<OcrPageResult> RecognizePageAsync(PdfDocument doc, int page, IOcrEngine engine, string language,
        bool deskew = true, int dpi = DefaultDpi, CancellationToken ct = default)
    {
        double scale = dpi / 72.0;
        var bmp = RenderToBitmap(doc, page, scale, ct); // native render buffer is freed before OCR starts
        try
        {
            double skew = deskew ? OcrPreprocess.EstimateSkew(bmp) : 0;
            if (skew != 0)
            {
                var rotated = OcrPreprocess.Rotate(bmp, skew); // Skia's positive angle is clockwise on screen
                bmp.Dispose(); bmp = rotated;
            }
            var r = await engine.RecognizeAsync(bmp, language, ct).ConfigureAwait(false);
            return new OcrPageResult { ImageWidth = bmp.Width, ImageHeight = bmp.Height, Scale = scale, SkewDegrees = skew, Words = r.Words, Engine = r.Engine };
        }
        finally { bmp.Dispose(); }
    }

    public static unsafe SKBitmap RenderToBitmap(PdfDocument doc, int page, double scale, CancellationToken ct)
    {
        using var buf = doc.RenderPage(page, scale, RenderOptions.Export, GatePriority.Background, ct) ?? throw new OperationCanceledException();
        var bmp = new SKBitmap(new SKImageInfo(buf.Width, buf.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        Buffer.MemoryCopy((void*)buf.Pointer, (void*)bmp.GetPixels(), (long)bmp.RowBytes * bmp.Height, buf.ByteCount);
        return bmp;
    }
}
