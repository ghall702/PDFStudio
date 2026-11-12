using System.Buffers.Binary;
using System.IO.Compression;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using SkiaSharp;

namespace PdfStudio.Core.Tools;

public enum PageImageFormat { Png, Jpeg, Tiff, WebP }

public sealed record PageExportOptions
{
    public PageImageFormat Format { get; init; } = PageImageFormat.Png;
    public int Dpi { get; init; } = 150;
    public int JpegQuality { get; init; } = 90;
    public bool Grayscale { get; init; }
    public bool TransparentBackground { get; init; }
    /// <summary>Write a .zip instead of individual files.</summary>
    public bool Zip { get; init; }
    public string FileNamePattern { get; init; } = "{name} - page {page}";
}

public sealed record ExportProgress(int Done, int Total, string? CurrentFile);

/// <summary>Renders pages to image files (each page rendered, encoded and released before the next).</summary>
public static unsafe class PageImageExporter
{
    public static IReadOnlyList<string> Export(PdfDocument doc, IReadOnlyList<int> pages, string destination, PageExportOptions o,
        IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        string ext = o.Format switch { PageImageFormat.Jpeg => ".jpg", PageImageFormat.Tiff => ".tif", PageImageFormat.WebP => ".webp", _ => ".png" };
        var written = new List<string>();
        ZipArchive? zip = null;
        FileStream? zipStream = null;
        if (o.Zip)
        {
            zipStream = new FileStream(destination, FileMode.Create, FileAccess.Write);
            zip = new ZipArchive(zipStream, ZipArchiveMode.Create);
        }
        else Directory.CreateDirectory(destination);
        try
        {
            int digits = Math.Max(2, doc.PageCount.ToString().Length);
            for (int k = 0; k < pages.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                int p = pages[k];
                var name = Sanitize(o.FileNamePattern.Replace("{name}", doc.DisplayName).Replace("{page}", (p + 1).ToString().PadLeft(digits, '0'))) + ext;
                var bytes = RenderEncoded(doc, p, o, ct);
                if (zip != null)
                {
                    var e = zip.CreateEntry(name, o.Format is PageImageFormat.Png or PageImageFormat.Tiff ? System.IO.Compression.CompressionLevel.NoCompression : System.IO.Compression.CompressionLevel.Optimal);
                    using var s = e.Open(); s.Write(bytes);
                    written.Add(name);
                }
                else
                {
                    var path = UniquePath(Path.Combine(destination, name));
                    File.WriteAllBytes(path, bytes);
                    written.Add(path);
                }
                progress?.Report(new ExportProgress(k + 1, pages.Count, name));
            }
        }
        finally { zip?.Dispose(); zipStream?.Dispose(); }
        return o.Zip ? new[] { destination } : written;
    }

    public static byte[] RenderEncoded(PdfDocument doc, int page, PageExportOptions o, CancellationToken ct = default)
    {
        var ro = new RenderOptions
        {
            Flags = Native.FlagAnnot | (o.Grayscale ? Native.FlagGrayscale : 0), Progressive = false,
            PaperColor = o.TransparentBackground && o.Format is PageImageFormat.Png or PageImageFormat.WebP ? 0x00FFFFFFu : 0xFFFFFFFFu,
        };
        using var buf = doc.RenderPage(page, o.Dpi / 72.0, ro, GatePriority.Background, ct) ?? throw new OperationCanceledException();
        return Encode(buf, o.Format, o.JpegQuality, o.Dpi, o.Grayscale);
    }

    public static byte[] Encode(PixelBuffer buf, PageImageFormat format, int quality, int dpi, bool gray)
    {
        if (format == PageImageFormat.Tiff) return TiffWriter.Write(buf, dpi, gray);
        using var bmp = new SKBitmap();
        bmp.InstallPixels(new SKImageInfo(buf.Width, buf.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul), buf.Pointer, buf.Stride);
        var f = format switch { PageImageFormat.Jpeg => SKEncodedImageFormat.Jpeg, PageImageFormat.WebP => SKEncodedImageFormat.Webp, _ => SKEncodedImageFormat.Png };
        return ImageEditor.Encode(bmp, f, format == PageImageFormat.Png ? 100 : quality);
    }

    internal static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\' or '/' ? '_' : c)).Trim();

    internal static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!; var name = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        for (int i = 2; ; i++) { var p = Path.Combine(dir, $"{name} {i}{ext}"); if (!File.Exists(p)) return p; }
    }
}

/// <summary>Minimal baseline TIFF writer: RGB(A) or grayscale, Deflate (Adobe) compression, resolution tags.</summary>
public static unsafe class TiffWriter
{
    public static byte[] Write(PixelBuffer buf, int dpi, bool gray)
    {
        int w = buf.Width, h = buf.Height, spp = gray ? 1 : 3;
        var raw = new byte[(long)w * h * spp + h];
        byte* src = (byte*)buf.Pointer;
        long o = 0;
        for (int y = 0; y < h; y++)
        {
            byte* row = src + (long)y * buf.Stride;
            for (int x = 0; x < w; x++)
            {
                byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2];
                if (gray) raw[o++] = (byte)((r * 299 + g * 587 + b * 114) / 1000);
                else { raw[o++] = r; raw[o++] = g; raw[o++] = b; }
            }
        }
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(raw, 0, (int)o);
            compressed = ms.ToArray();
        }
        var tags = new List<(ushort tag, ushort type, uint count, uint value)>();
        using var outMs = new MemoryStream();
        var bw = new BinaryWriter(outMs);
        bw.Write((byte)'I'); bw.Write((byte)'I'); bw.Write((ushort)42); bw.Write(8u);
        // Data first (after header), then extra values, then IFD.
        long dataOff = 8;
        bw.Write(compressed);
        long bpsOff = outMs.Position; for (int i = 0; i < spp; i++) bw.Write((ushort)8);
        long resOff = outMs.Position; bw.Write((uint)dpi); bw.Write(1u); bw.Write((uint)dpi); bw.Write(1u);
        if (outMs.Position % 2 == 1) bw.Write((byte)0);
        long ifd = outMs.Position;
        tags.Add((256, 4, 1, (uint)w));
        tags.Add((257, 4, 1, (uint)h));
        tags.Add((258, 3, (uint)spp, spp == 1 ? 8u : (uint)bpsOff));
        tags.Add((259, 3, 1, 8)); // Adobe Deflate
        tags.Add((262, 3, 1, gray ? 1u : 2u));
        tags.Add((273, 4, 1, (uint)dataOff));
        tags.Add((277, 3, 1, (uint)spp));
        tags.Add((278, 4, 1, (uint)h));
        tags.Add((279, 4, 1, (uint)compressed.Length));
        tags.Add((282, 5, 1, (uint)resOff));
        tags.Add((283, 5, 1, (uint)resOff + 8));
        tags.Add((296, 3, 1, 2)); // inches
        bw.Write((ushort)tags.Count);
        foreach (var t in tags)
        {
            bw.Write(t.tag); bw.Write(t.type); bw.Write(t.count);
            if (t.type == 3 && t.count == 1) { bw.Write((ushort)t.value); bw.Write((ushort)0); } else bw.Write(t.value);
        }
        bw.Write(0u);
        var bytes = outMs.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)ifd);
        return bytes;
    }
}

public sealed record EmbeddedImageInfo(ImageRef Ref, int Occurrences)
{
    public string Description => $"{Ref.PixelWidth} × {Ref.PixelHeight} {(Ref.Extension == ".jpg" ? "JPEG" : Ref.Extension == ".jp2" ? "JPEG 2000" : "PNG")}, page {Ref.PageIndex + 1}";
}

/// <summary>Extracts the actual image resources (not page renders): JPEG/JPEG 2000 bytes as stored, others as lossless PNG.</summary>
public static class EmbeddedImageExtractor
{
    public static List<EmbeddedImageInfo> Scan(PdfDocument doc, IEnumerable<int> pages, int minWidth = 32, int minHeight = 32, bool dedupe = true,
        IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var list = new List<EmbeddedImageInfo>();
        var seen = new Dictionary<ulong, int>();
        var pageList = pages.ToList();
        int k = 0;
        foreach (var p in pageList)
        {
            foreach (var r in PdfImageWalker.Enumerate(doc, new[] { p }, hashData: dedupe, ct))
            {
                if (r.PixelWidth < minWidth || r.PixelHeight < minHeight) continue;
                if (dedupe && seen.TryGetValue(r.Hash, out var idx)) { list[idx] = list[idx] with { Occurrences = list[idx].Occurrences + 1 }; continue; }
                if (dedupe) seen[r.Hash] = list.Count;
                list.Add(new EmbeddedImageInfo(r, 1));
            }
            progress?.Report(new ExportProgress(++k, pageList.Count, null));
        }
        return list;
    }

    public static (byte[] data, string extension) Extract(PdfDocument doc, ImageRef r)
        => doc.WithPage(r.PageIndex, page =>
        {
            var obj = PdfImageWalker.Resolve(page, r.Path);
            if (obj == IntPtr.Zero) throw new InvalidOperationException("The image is no longer in the document.");
            return ImageEditor.ExportObject(doc.Handle, page, obj);
        }, GatePriority.Background);

    /// <summary>Small preview (longest side <paramref name="max"/> px) for the picker grid.</summary>
    public static unsafe byte[] Thumbnail(PdfDocument doc, ImageRef r, int max = 256)
        => doc.WithPage(r.PageIndex, page =>
        {
            var obj = PdfImageWalker.Resolve(page, r.Path);
            using var bmp = ImageEditor.ToSkBitmap(doc.Handle, page, obj, rendered: true) ?? throw new InvalidOperationException();
            double s = Math.Min(1, max / (double)Math.Max(bmp.Width, bmp.Height));
            using var small = bmp.Resize(new SKImageInfo(Math.Max(1, (int)(bmp.Width * s)), Math.Max(1, (int)(bmp.Height * s)), SKColorType.Bgra8888, SKAlphaType.Unpremul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            return ImageEditor.Encode(small, SKEncodedImageFormat.Png, 100);
        }, GatePriority.Background);

    public static IReadOnlyList<string> ExportAll(PdfDocument doc, IReadOnlyList<EmbeddedImageInfo> items, string destination, bool zip,
        IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var written = new List<string>();
        using var zs = zip ? new FileStream(destination, FileMode.Create) : null;
        using var za = zs != null ? new ZipArchive(zs, ZipArchiveMode.Create) : null;
        if (!zip) Directory.CreateDirectory(destination);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (data, ext) = Extract(doc, items[i].Ref);
            var baseName = PageImageExporter.Sanitize($"{doc.DisplayName} - page {items[i].Ref.PageIndex + 1} - image {i + 1}");
            var name = baseName + ext;
            for (int n = 2; !used.Add(name); n++) name = $"{baseName} ({n}){ext}";
            if (za != null) { using var s = za.CreateEntry(name, ext == ".png" ? System.IO.Compression.CompressionLevel.NoCompression : System.IO.Compression.CompressionLevel.NoCompression).Open(); s.Write(data); written.Add(name); }
            else { var path = PageImageExporter.UniquePath(Path.Combine(destination, name)); File.WriteAllBytes(path, data); written.Add(path); }
            progress?.Report(new ExportProgress(i + 1, items.Count, name));
        }
        return zip ? new[] { destination } : written;
    }
}

/// <summary>Packs result files into a ZIP (flat; duplicate names get a number).</summary>
public static class OutputPackaging
{
    public static string Zip(IReadOnlyList<string> files, string zipPath, bool deleteSources = false)
    {
        var tmp = zipPath + ".tmp";
        using (var fs = File.Create(tmp))
        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                var name = Path.GetFileName(f); int k = 2;
                while (!used.Add(name)) name = $"{Path.GetFileNameWithoutExtension(f)} ({k++}){Path.GetExtension(f)}";
                zip.CreateEntryFromFile(f, name, System.IO.Compression.CompressionLevel.Fastest);
            }
        }
        File.Move(tmp, zipPath, true);
        if (deleteSources) foreach (var f in files) try { File.Delete(f); } catch { }
        return zipPath;
    }
}

/// <summary>Output naming shared by tools: never overwrites, “name (2).pdf” style.</summary>
public static class OutputNames
{
    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!; var stem = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        for (int k = 2; ; k++) { var p = Path.Combine(dir, $"{stem} ({k}){ext}"); if (!File.Exists(p)) return p; }
    }

    public static string Safe(string name) => PageImageExporter.Sanitize(name);
}
