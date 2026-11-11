using System.IO.Hashing;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using SkiaSharp;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Tools;

public enum CompressionPreset { Extreme, Recommended, Low, Custom }

public sealed record CompressionSettings
{
    public CompressionPreset Level { get; init; } = CompressionPreset.Recommended;
    /// <summary>Images displayed above this resolution are downsampled to it.</summary>
    public int MaxImageDpi { get; init; } = 150;
    /// <summary>Only downsample when the image is at least this much above the target (avoids pointless re-encodes).</summary>
    public double DownsampleThreshold { get; init; } = 1.3;
    public int JpegQuality { get; init; } = 72;
    public bool Grayscale { get; init; }
    /// <summary>Re-encode JPEGs that are already at/below the target resolution when they are stored at high quality.</summary>
    public bool RecompressJpeg { get; init; } = true;
    /// <summary>Convert lossless photographic images (Flate) to JPEG.</summary>
    public bool ConvertLosslessPhotos { get; init; } = true;
    public int MinImagePixels { get; init; } = 64 * 64;
    public bool RemoveMetadata { get; init; }

    public static CompressionSettings Extreme => new() { Level = CompressionPreset.Extreme, MaxImageDpi = 96, DownsampleThreshold = 1.1, JpegQuality = 55, RemoveMetadata = true };
    public static CompressionSettings Recommended => new() { Level = CompressionPreset.Recommended, MaxImageDpi = 150, DownsampleThreshold = 1.25, JpegQuality = 72 };
    public static CompressionSettings Low => new() { Level = CompressionPreset.Low, MaxImageDpi = 220, DownsampleThreshold = 1.5, JpegQuality = 85, RecompressJpeg = false };
    public static CompressionSettings For(CompressionPreset l) => l switch { CompressionPreset.Extreme => Extreme, CompressionPreset.Low => Low, _ => Recommended };
}

public sealed record CompressionEstimate(CompressionPreset Level, long OriginalBytes, long EstimatedBytes, int ImagesAffected, bool FromTrials)
{
    public double ReductionPercent => OriginalBytes == 0 ? 0 : 100.0 * (OriginalBytes - EstimatedBytes) / OriginalBytes;
}

public sealed record CompressionResult(long OriginalBytes, long OutputBytes, int ImagesRecompressed, int ImagesSkipped, int SignaturesInvalidated, TimeSpan Elapsed)
{
    public double ReductionPercent => OriginalBytes == 0 ? 0 : 100.0 * (OriginalBytes - OutputBytes) / OriginalBytes;
}

public sealed record CompressionProgress(int Page, int PageCount, string Stage);

/// <summary>
/// Offline PDF compression. Images are re-encoded in place (so a picture shared by many pages is processed once),
/// text, fonts, vector content, links and structure are untouched, and the result is written to a new file.
/// Estimates come from analysing every image and actually compressing a sample of them with each preset.
/// </summary>
public static unsafe class PdfCompressor
{
    private enum Action { Keep, Recompress }

    private static (Action action, double scale) Decide(ImageRef img, CompressionSettings s)
    {
        if ((long)img.PixelWidth * img.PixelHeight < s.MinImagePixels) return (Action.Keep, 1);
        if (img.FilterCount > 1 || img.Filter is "JBIG2Decode" or "CCITTFaxDecode" or "JPXDecode") return (Action.Keep, 1); // bilevel/special codecs are already compact
        double dpi = img.Dpi;
        double scale = dpi > s.MaxImageDpi * s.DownsampleThreshold ? s.MaxImageDpi / dpi : 1;
        bool isJpeg = img.Filter == "DCTDecode";
        double bpp = img.RawLength * 8.0 / Math.Max(1, (long)img.PixelWidth * img.PixelHeight);
        if (scale < 1) return (Action.Recompress, scale);
        if (s.Grayscale) return (Action.Recompress, 1);
        if (isJpeg) return s.RecompressJpeg && bpp > TargetBpp(s.JpegQuality) * 1.4 ? (Action.Recompress, 1) : (Action.Keep, 1);
        if (s.ConvertLosslessPhotos && bpp > 4) return (Action.Recompress, 1); // looks photographic
        return (Action.Keep, 1);
    }

    /// <summary>Typical bits/pixel of a photo JPEG at a quality (used only to decide whether re-encoding can help).</summary>
    private static double TargetBpp(int q) => q >= 85 ? 2.2 : q >= 70 ? 1.4 : q >= 55 ? 1.0 : 0.8;

    /// <summary>Encodes one image with settings; null when it should be kept (not smaller, transparent, graphic…).</summary>
    private static byte[]? EncodeImage(IntPtr docHandle, IntPtr page, IntPtr obj, ImageRef img, CompressionSettings s, double scale)
    {
        using var bmp = ImageEditor.ToSkBitmap(docHandle, page, obj, rendered: false);
        if (bmp == null) return null;
        if (img.Filter != "DCTDecode" && scale >= 1 && !s.Grayscale && LooksGraphic(bmp)) return null; // screenshots/diagrams stay lossless
        int w = Math.Max(1, (int)Math.Round(bmp.Width * scale)), h = Math.Max(1, (int)Math.Round(bmp.Height * scale));
        SKBitmap work = bmp;
        SKBitmap? scaled = null, gray = null;
        try
        {
            if (w != bmp.Width || h != bmp.Height)
            {
                scaled = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                bmp.ScalePixels(scaled, new SKSamplingOptions(SKCubicResampler.Mitchell));
                work = scaled;
            }
            if (s.Grayscale)
            {
                gray = new SKBitmap(new SKImageInfo(work.Width, work.Height, SKColorType.Gray8, SKAlphaType.Opaque));
                using (var c = new SKCanvas(gray))
                using (var p = new SKPaint { ColorFilter = SKColorFilter.CreateColorMatrix(new float[] { 0.299f, 0.587f, 0.114f, 0, 0, 0.299f, 0.587f, 0.114f, 0, 0, 0.299f, 0.587f, 0.114f, 0, 0, 0, 0, 0, 1, 0 }) })
                    c.DrawBitmap(work, 0, 0, p);
                work = gray;
            }
            var jpg = ImageEditor.Encode(work, SKEncodedImageFormat.Jpeg, s.JpegQuality);
            return jpg.Length < img.RawLength * 0.92 ? jpg : null;
        }
        finally { scaled?.Dispose(); gray?.Dispose(); }
    }

    /// <summary>Few distinct colours ⇒ diagram/screenshot/text: JPEG would add artefacts and often grow the file.</summary>
    private static bool LooksGraphic(SKBitmap b)
    {
        var colors = new HashSet<uint>();
        int step = Math.Max(1, (int)Math.Sqrt((double)b.Width * b.Height / 20000));
        for (int y = 0; y < b.Height; y += step)
            for (int x = 0; x < b.Width; x += step)
            {
                colors.Add((uint)b.GetPixel(x, y) & 0xF8F8F8);
                if (colors.Count > 600) return false;
            }
        return true;
    }

    // ------------------------------------------------------------------ estimate

    public static IReadOnlyList<CompressionEstimate> Estimate(string path, IEnumerable<CompressionSettings> presets, string? password = null,
        IProgress<CompressionProgress>? progress = null, CancellationToken ct = default)
    {
        using var doc = PdfDocument.Open(path, password);
        long fileSize = new FileInfo(path).Length;
        var images = new List<ImageRef>();
        foreach (var img in PdfImageWalker.Enumerate(doc, Enumerable.Range(0, doc.PageCount), hashData: false, ct))
        {
            images.Add(img);
            if (images.Count % 50 == 0) progress?.Report(new CompressionProgress(img.PageIndex + 1, doc.PageCount, "Analysing images"));
        }
        // Count each distinct stream once (shared XObjects): identical (length, size, filter) ≈ same stream.
        var unique = images.GroupBy(i => (i.RawLength, i.PixelWidth, i.PixelHeight, i.Filter)).Select(g => g.OrderByDescending(x => x.Dpi).First()).ToList();
        long imageBytes = unique.Sum(i => i.RawLength);
        long other = Math.Max(0, fileSize - imageBytes);

        var results = new List<CompressionEstimate>();
        // Trial-compress a byte-weighted sample (largest images + spread), max ~16 per preset.
        var sample = unique.OrderByDescending(i => i.RawLength).Take(8)
            .Concat(unique.Where((_, k) => k % Math.Max(1, unique.Count / 8) == 0).Take(8)).Distinct().ToList();
        foreach (var s in presets)
        {
            ct.ThrowIfCancellationRequested();
            // Actual ratios from trial encodes, grouped by kind (downsampled?, already JPEG?).
            var measured = new Dictionary<ImageRef, double>();
            var kinds = new Dictionary<(bool, bool), (double ratioBytes, double bytes)>();
            foreach (var img in sample)
            {
                var (a, scale) = Decide(img, s);
                if (a == Action.Keep) continue;
                var enc = doc.WithPage(img.PageIndex, page =>
                {
                    var obj = PdfImageWalker.Resolve(page, img.Path);
                    return obj == IntPtr.Zero ? null : EncodeImage(doc.Handle, page, obj, img, s, scale);
                }, GatePriority.Background);
                double r = enc == null ? 1 : enc.Length / (double)img.RawLength;
                measured[img] = r;
                var k = (scale < 1, img.Filter == "DCTDecode");
                var cur = kinds.GetValueOrDefault(k);
                kinds[k] = (cur.ratioBytes + r * img.RawLength, cur.bytes + img.RawLength);
            }
            double overall = kinds.Values.Sum(v => v.bytes) is var tb && tb > 0 ? kinds.Values.Sum(v => v.ratioBytes) / tb : double.NaN;
            long est = other;
            int affected = 0;
            foreach (var img in unique)
            {
                var (a, scale) = Decide(img, s);
                if (a == Action.Keep) { est += img.RawLength; continue; }
                affected++;
                double r;
                if (measured.TryGetValue(img, out var m)) r = m;
                else if (kinds.TryGetValue((scale < 1, img.Filter == "DCTDecode"), out var kv) && kv.bytes > 0) r = kv.ratioBytes / kv.bytes;
                else if (!double.IsNaN(overall)) r = overall;
                else r = scale < 1 ? scale * scale * 0.8 : 0.6; // no trial possible: conservative heuristic
                est += (long)(img.RawLength * Math.Clamp(r, 0.01, 1));
            }
            results.Add(new CompressionEstimate(s.Level, fileSize, Math.Min(fileSize, est), affected, measured.Count > 0));
        }
        return results;
    }

    // ------------------------------------------------------------------ compress

    /// <summary>
    /// Pass 1 (PDFium, page by page, low memory): decide and encode every distinct image once, keyed by a hash of its
    /// stored bytes. Pass 2 (PDF object level): replace exactly those image streams in place, so images shared
    /// between pages stay shared and content streams, fonts, bookmarks, forms and links are not rewritten.
    /// </summary>
    public static CompressionResult Compress(string inputPath, string outputPath, CompressionSettings s, string? password = null,
        IProgress<CompressionProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.Equals(Path.GetFullPath(inputPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a different file name: the original is never overwritten by compression.");
        var t0 = DateTime.UtcNow;
        long original = new FileInfo(inputPath).Length;
        int skipped = 0, sigs;
        var replacements = new Dictionary<ulong, ImageReplacement>();
        var decided = new HashSet<ulong>();
        using (var doc = PdfDocument.Open(inputPath, password))
        {
            sigs = doc.SignatureCount;
            for (int p = 0; p < doc.PageCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new CompressionProgress(p + 1, doc.PageCount, "Compressing images"));
                foreach (var img in PdfImageWalker.Enumerate(doc, new[] { p }, hashData: true, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!decided.Add(img.Hash)) continue; // shared image: already handled on an earlier page
                    var (a, scale) = Decide(img, s);
                    if (a == Action.Keep) { skipped++; continue; }
                    var rep = doc.WithPage(p, page =>
                    {
                        var obj = PdfImageWalker.Resolve(page, img.Path);
                        if (obj == IntPtr.Zero) return null;
                        var jpg = EncodeImage(doc.Handle, page, obj, img, s, scale);
                        if (jpg == null) return null;
                        using var codec = SKCodec.Create(new SKMemoryStream(jpg));
                        return new ImageReplacement(jpg, codec!.Info.Width, codec.Info.Height, s.Grayscale);
                    }, GatePriority.Background);
                    if (rep != null) replacements[img.Hash] = rep; else skipped++;
                }
                if (p % 8 == 7) { using (PdfiumGate.Enter(GatePriority.Background)) doc.CloseAllPages(); }
            }
        }
        ct.ThrowIfCancellationRequested();
        progress?.Report(new CompressionProgress(0, 0, "Writing file"));
        int done = replacements.Count == 0 && !s.RemoveMetadata ? 0
            : PdfStreamRewriter.ReplaceImages(inputPath, outputPath, password, replacements, s.RemoveMetadata, ct);
        // Never hand back a bigger file: if nothing helped, the output is an exact copy of the original.
        if (done == 0 && !s.RemoveMetadata || new FileInfo(outputPath).Length >= original) { File.Copy(inputPath, outputPath, true); done = 0; }
        return new CompressionResult(original, new FileInfo(outputPath).Length, done, skipped + (replacements.Count - done), sigs, DateTime.UtcNow - t0);
    }
}

public sealed record ImageReplacement(byte[] Jpeg, int Width, int Height, bool Gray);
