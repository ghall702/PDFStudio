using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using SkiaSharp;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Conversion;

public enum PaperSize { FitImage, A4, Letter, A3, Legal, A5 }
public enum ImagePageOrientation { Auto, Portrait, Landscape }

public sealed class ImagesToPdfOptions
{
    public PaperSize Paper { get; init; } = PaperSize.FitImage;
    public ImagePageOrientation Orientation { get; init; } = ImagePageOrientation.Auto;
    public float MarginPt { get; init; } = 0;
    /// <summary>Re-encode non-JPEG images as JPEG at this quality (0 = keep lossless).</summary>
    public int JpegQuality { get; init; } = 0;
    /// <summary>Fill the page (crop the overflow at the page edge) instead of fitting the whole image.</summary>
    public bool Fill { get; init; }
}

public static unsafe class PaperSizes
{
    public static (float w, float h) Points(PaperSize p) => p switch
    {
        PaperSize.A4 => (595.28f, 841.89f), PaperSize.Letter => (612, 792), PaperSize.A3 => (841.89f, 1190.55f),
        PaperSize.Legal => (612, 1008), PaperSize.A5 => (419.53f, 595.28f), _ => (595.28f, 841.89f),
    };
}

/// <summary>Builds PDFs from images. JPEGs are embedded byte-for-byte (no generation loss).</summary>
public static unsafe class ImagesToPdf
{
    public static void Convert(IReadOnlyList<string> imagePaths, string outputPath, ImagesToPdfOptions? options = null,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        options ??= new ImagesToPdfOptions();
        using var doc = PdfDocument.CreateNew(Path.GetFileNameWithoutExtension(outputPath));
        for (int i = 0; i < imagePaths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            AppendImagePage(doc, File.ReadAllBytes(imagePaths[i]), options);
            progress?.Report((i + 1.0) / imagePaths.Count);
        }
        doc.Save(outputPath, new SaveOptions { BecomeDocumentPath = false });
    }

    /// <summary>Adds a page containing one image (no undo entry; used by converters and generators).</summary>
    public static void AppendImagePage(PdfDocument doc, byte[] encoded, ImagesToPdfOptions options)
    {
        using var g = PdfiumGate.Enter(GatePriority.Background);
        int pw, ph;
        bool isJpeg = encoded.Length > 3 && encoded[0] == 0xFF && encoded[1] == 0xD8;
        if (!isJpeg && options.JpegQuality > 0)
        {
            using var bmp = SKBitmap.Decode(encoded) ?? throw new InvalidOperationException("Unsupported image.");
            if (ImageEditor.IsOpaque(bmp)) { encoded = ImageEditor.Encode(bmp, SKEncodedImageFormat.Jpeg, options.JpegQuality); isJpeg = true; }
        }
        using (var codec = SKCodec.Create(new SKMemoryStream(encoded)) ?? throw new InvalidOperationException("Unsupported image format."))
        { pw = codec.Info.Width; ph = codec.Info.Height; }

        float imgW = pw * 72f / 150f, imgH = ph * 72f / 150f; // FitImage: 150 dpi
        float pageW, pageH;
        if (options.Paper == PaperSize.FitImage) { pageW = imgW + 2 * options.MarginPt; pageH = imgH + 2 * options.MarginPt; }
        else
        {
            (pageW, pageH) = PaperSizes.Points(options.Paper);
            bool land = options.Orientation == ImagePageOrientation.Landscape || options.Orientation == ImagePageOrientation.Auto && pw > ph;
            if (land) (pageW, pageH) = (pageH, pageW);
        }
        int index = doc.PageCount;
        doc.CloseAllPages();
        var page = FPDFPage_New(doc.Handle, index, pageW, pageH);
        try
        {
            var obj = ImageEditor.CreateImageObject(doc, page, encoded, out _, out _);
            float boxW = pageW - 2 * options.MarginPt, boxH = pageH - 2 * options.MarginPt;
            float s = options.Fill ? Math.Max(pageW / pw, pageH / ph) : Math.Min(boxW / pw, boxH / ph);
            if (options.Paper == PaperSize.FitImage) s = imgW / pw;
            float w = pw * s, h = ph * s;
            var m = new FsMatrix(w, 0, 0, h, (pageW - w) / 2, (pageH - h) / 2);
            FPDFPageObj_SetMatrix(obj, &m);
            FPDFPage_InsertObject(page, obj);
            FPDFPage_GenerateContent(page);
        }
        finally { FPDF_ClosePage(page); }
        doc.AppendRegistryPage(pageW, pageH);
    }
}
