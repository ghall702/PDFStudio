using System.Text;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using SkiaSharp;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Editing;

/// <summary>An image object placed on a page.</summary>
public sealed class PageImage
{
    public int ObjectIndex { get; init; }
    public RectF Bounds { get; init; }
    public FsMatrix Matrix { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public string Filter { get; init; } = "";
    public long EncodedLength { get; init; }
    public float EffectiveDpi => Bounds.Width > 0 ? PixelWidth / (Bounds.Width / 72f) : 0;
    public string SuggestedExtension => Filter switch { "DCTDecode" => ".jpg", "JPXDecode" => ".jp2", _ => ".png" };
}

public enum ImageFit { Contain, Stretch }

/// <summary>
/// Select, export, replace, crop, rotate, move/resize, delete and insert images. Every change affects only the selected
/// placement: a replacement is a new image object, so an XObject shared with other pages is left untouched.
/// </summary>
public static unsafe class ImageEditor
{
    public static List<PageImage> GetImages(PdfDocument doc, int pageIndex)
        => doc.WithPage(pageIndex, page => ReadImages(page));

    internal static List<PageImage> ReadImages(IntPtr page)
    {
        var list = new List<PageImage>();
        int n = FPDFPage_CountObjects(page);
        for (int i = 0; i < n; i++)
        {
            var obj = FPDFPage_GetObject(page, i);
            if (FPDFPageObj_GetType(obj) != PageObjImage) continue;
            list.Add(Describe(obj, i));
        }
        return list;
    }

    internal static PageImage Describe(IntPtr obj, int index)
    {
        float l, b, r, t;
        FPDFPageObj_GetBounds(obj, &l, &b, &r, &t);
        FsMatrix m;
        FPDFPageObj_GetMatrix(obj, &m);
        uint w = 0, h = 0;
        FPDFImageObj_GetImagePixelSize(obj, &w, &h);
        return new PageImage
        {
            ObjectIndex = index, Bounds = new RectF(l, b, r, t), Matrix = m, PixelWidth = (int)w, PixelHeight = (int)h,
            Filter = LastFilter(obj), EncodedLength = (long)FPDFImageObj_GetImageDataRaw(obj, null, new CULong(0)).Value,
        };
    }

    internal static string LastFilter(IntPtr obj)
    {
        int n = FPDFImageObj_GetImageFilterCount(obj);
        if (n <= 0) return "";
        var len = (int)FPDFImageObj_GetImageFilter(obj, n - 1, null, new CULong(0)).Value;
        if (len <= 1) return "";
        var buf = new byte[len];
        fixed (byte* p = buf) FPDFImageObj_GetImageFilter(obj, n - 1, p, new CULong((nuint)len));
        return Encoding.ASCII.GetString(buf, 0, len - 1);
    }

    public static PageImage? HitTest(IEnumerable<PageImage> images, float x, float y)
        => images.Where(i => i.Bounds.Contains(x, y)).OrderBy(i => i.Bounds.Width * i.Bounds.Height).FirstOrDefault();

    // ------------------------------------------------------------------ export

    /// <summary>The image as a file: original bytes for JPEG/JPEG 2000, otherwise lossless PNG (with transparency).</summary>
    public static (byte[] data, string extension) Export(PdfDocument doc, int pageIndex, PageImage image)
        => doc.WithPage(pageIndex, page =>
        {
            var obj = Resolve(page, image);
            return ExportObject(doc.Handle, page, obj);
        });

    internal static (byte[] data, string extension) ExportObject(IntPtr docHandle, IntPtr page, IntPtr obj)
    {
        var filter = LastFilter(obj);
        int filterCount = FPDFImageObj_GetImageFilterCount(obj);
        if ((filter == "DCTDecode" || filter == "JPXDecode") && filterCount == 1 && !HasSoftMask(docHandle, page, obj))
        {
            var raw = RawData(obj);
            if (raw.Length > 0) return (raw, filter == "DCTDecode" ? ".jpg" : ".jp2");
        }
        using var bmp = ToSkBitmap(docHandle, page, obj, rendered: true) ?? throw new InvalidOperationException("The image could not be decoded.");
        return (Encode(bmp, SKEncodedImageFormat.Png, 100), ".png");
    }

    internal static byte[] RawData(IntPtr obj)
    {
        var len = (long)FPDFImageObj_GetImageDataRaw(obj, null, new CULong(0)).Value;
        if (len <= 0 || len > int.MaxValue) return Array.Empty<byte>();
        var buf = GC.AllocateUninitializedArray<byte>((int)len);
        fixed (byte* p = buf) FPDFImageObj_GetImageDataRaw(obj, p, new CULong((nuint)len));
        return buf;
    }

    /// <summary>True when the rendered image has transparent pixels (SMask/Mask).</summary>
    internal static bool HasSoftMask(IntPtr doc, IntPtr page, IntPtr obj)
    {
        if (FPDFPageObj_HasTransparency(obj) != 0) return true;
        return false;
    }

    /// <summary>Decodes an image object to a Skia bitmap. rendered=true applies masks/decode arrays (BGRA with alpha).</summary>
    internal static SKBitmap? ToSkBitmap(IntPtr doc, IntPtr page, IntPtr obj, bool rendered)
    {
        IntPtr fb = rendered ? FPDFImageObj_GetRenderedBitmap(doc, page, obj) : IntPtr.Zero;
        if (fb == IntPtr.Zero) fb = FPDFImageObj_GetBitmap(obj);
        if (fb == IntPtr.Zero) return null;
        try { return FromPdfiumBitmap(fb); }
        finally { FPDFBitmap_Destroy(fb); }
    }

    internal static SKBitmap FromPdfiumBitmap(IntPtr fb)
    {
        int w = FPDFBitmap_GetWidth(fb), h = FPDFBitmap_GetHeight(fb), stride = FPDFBitmap_GetStride(fb), fmt = FPDFBitmap_GetFormat(fb);
        byte* src = (byte*)FPDFBitmap_GetBuffer(fb);
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        byte* dst = (byte*)bmp.GetPixels();
        int dstStride = bmp.RowBytes;
        for (int y = 0; y < h; y++)
        {
            byte* s = src + (long)y * stride, d = dst + (long)y * dstStride;
            switch (fmt)
            {
                case BitmapBgra: Buffer.MemoryCopy(s, d, dstStride, w * 4); break;
                case BitmapBgrx: for (int x = 0; x < w; x++) { d[x * 4] = s[x * 4]; d[x * 4 + 1] = s[x * 4 + 1]; d[x * 4 + 2] = s[x * 4 + 2]; d[x * 4 + 3] = 255; } break;
                case BitmapBgr: for (int x = 0; x < w; x++) { d[x * 4] = s[x * 3]; d[x * 4 + 1] = s[x * 3 + 1]; d[x * 4 + 2] = s[x * 3 + 2]; d[x * 4 + 3] = 255; } break;
                case BitmapGray: for (int x = 0; x < w; x++) { d[x * 4] = d[x * 4 + 1] = d[x * 4 + 2] = s[x]; d[x * 4 + 3] = 255; } break;
                default: throw new NotSupportedException("Unknown bitmap format " + fmt);
            }
        }
        return bmp;
    }

    public static byte[] Encode(SKBitmap bmp, SKEncodedImageFormat format, int quality)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, quality) ?? throw new InvalidOperationException("Encoding failed.");
        return data.ToArray();
    }

    // ------------------------------------------------------------------ edits

    private static IntPtr Resolve(IntPtr page, PageImage image)
    {
        var obj = FPDFPage_GetObject(page, image.ObjectIndex);
        if (obj == IntPtr.Zero || FPDFPageObj_GetType(obj) != PageObjImage)
            throw new InvalidOperationException("The image is no longer on the page.");
        return obj;
    }

    /// <summary>Creates an image object from encoded bytes (JPEG kept as-is; other formats stored losslessly).</summary>
    internal static IntPtr CreateImageObject(PdfDocument doc, IntPtr page, byte[] encoded, out int pixelW, out int pixelH)
    {
        var obj = FPDFPageObj_NewImageObj(doc.Handle);
        bool isJpeg = encoded.Length > 3 && encoded[0] == 0xFF && encoded[1] == 0xD8;
        if (isJpeg)
        {
            using var codec = SKCodec.Create(new SKMemoryStream(encoded));
            pixelW = codec?.Info.Width ?? 0; pixelH = codec?.Info.Height ?? 0;
            // CMYK/odd JPEGs PDFium can't embed directly fall through to the bitmap path.
            using var src = new MemoryByteSource(encoded);
            IntPtr p = page;
            if (pixelW > 0 && FPDFImageObj_LoadJpegFileInline(&p, 1, obj, src.Access) != 0) return obj;
        }
        using var bmp = SKBitmap.Decode(encoded) ?? throw new InvalidOperationException("The image format is not supported.");
        pixelW = bmp.Width; pixelH = bmp.Height;
        SetBitmap(page, obj, bmp);
        return obj;
    }

    internal static void SetBitmap(IntPtr page, IntPtr obj, SKBitmap bmp)
    {
        using var conv = bmp.ColorType == SKColorType.Bgra8888 && bmp.AlphaType != SKAlphaType.Premul ? null
            : ToUnpremulBgra(bmp);
        var b = conv ?? bmp;
        bool opaque = IsOpaque(b);
        var fb = FPDFBitmap_CreateEx(b.Width, b.Height, opaque ? BitmapBgrx : BitmapBgra, (void*)b.GetPixels(), b.RowBytes);
        try
        {
            IntPtr p = page;
            if (FPDFImageObj_SetBitmap(&p, 1, obj, fb) == 0) throw new InvalidOperationException("The image could not be stored.");
        }
        finally { FPDFBitmap_Destroy(fb); }
    }

    private static SKBitmap ToUnpremulBgra(SKBitmap src)
    {
        var dst = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!src.CopyTo(dst, SKColorType.Bgra8888)) using (var c = new SKCanvas(dst)) { c.Clear(SKColors.Transparent); c.DrawBitmap(src, 0, 0); }
        return dst;
    }

    internal static bool IsOpaque(SKBitmap b)
    {
        if (b.AlphaType == SKAlphaType.Opaque) return true;
        byte* p = (byte*)b.GetPixels();
        for (int y = 0; y < b.Height; y++)
        {
            byte* row = p + (long)y * b.RowBytes;
            for (int x = 0; x < b.Width; x++) if (row[x * 4 + 3] != 255) return false;
        }
        return true;
    }

    /// <summary>Replaces the selected image, keeping its position. Contain = fit inside the old frame without distortion.</summary>
    public static void Replace(PdfDocument doc, int pageIndex, PageImage image, byte[] newImage, ImageFit fit = ImageFit.Contain)
    {
        doc.EditPage(pageIndex, "Replace Image", page =>
        {
            var old = Resolve(page, image);
            FsMatrix m;
            FPDFPageObj_GetMatrix(old, &m);
            var obj = CreateImageObject(doc, page, newImage, out int pw, out int ph);
            var nm = fit == ImageFit.Contain && pw > 0 && ph > 0 ? FitMatrix(m, pw / (float)ph) : m;
            FPDFPageObj_SetMatrix(obj, &nm);
            FPDFPage_InsertObjectAtIndex(page, obj, (nuint)image.ObjectIndex);
            if (FPDFPage_RemoveObject(page, old) != 0) FPDFPageObj_Destroy(old);
            return true;
        });
    }

    /// <summary>Scales the image's frame to the new aspect ratio inside the old frame, centred (rotation kept).</summary>
    internal static FsMatrix FitMatrix(FsMatrix m, float aspect)
    {
        float lu = MathF.Sqrt(m.A * m.A + m.B * m.B), lv = MathF.Sqrt(m.C * m.C + m.D * m.D);
        if (lu <= 0 || lv <= 0) return m;
        float nlu = lu, nlv = lv;
        if (lu / lv > aspect) nlu = lv * aspect; else nlv = lu / aspect;
        float ux = m.A / lu, uy = m.B / lu, vx = m.C / lv, vy = m.D / lv;
        float ox = (lu - nlu) / 2, oy = (lv - nlv) / 2;
        return new FsMatrix(ux * nlu, uy * nlu, vx * nlv, vy * nlv, m.E + ux * ox + vx * oy, m.F + uy * ox + vy * oy);
    }

    /// <summary>Crops to a rectangle given as fractions of the image (origin top-left). Pixels outside are discarded.</summary>
    public static void Crop(PdfDocument doc, int pageIndex, PageImage image, float x, float y, float w, float h)
    {
        x = Math.Clamp(x, 0, 1); y = Math.Clamp(y, 0, 1); w = Math.Clamp(w, 0.001f, 1 - x); h = Math.Clamp(h, 0.001f, 1 - y);
        doc.EditPage(pageIndex, "Crop Image", page =>
        {
            var old = Resolve(page, image);
            FsMatrix m;
            FPDFPageObj_GetMatrix(old, &m);
            bool wasJpeg = LastFilter(old) == "DCTDecode";
            using var full = ToSkBitmap(doc.Handle, page, old, rendered: true) ?? throw new InvalidOperationException("The image could not be decoded.");
            var rect = SKRectI.Create((int)(x * full.Width), (int)(y * full.Height), Math.Max(1, (int)(w * full.Width)), Math.Max(1, (int)(h * full.Height)));
            using var cropped = new SKBitmap(new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            full.ExtractSubset(cropped, rect);
            using var copy = cropped.Copy();
            var obj = wasJpeg && IsOpaque(copy)
                ? CreateImageObject(doc, page, Encode(copy, SKEncodedImageFormat.Jpeg, 92), out _, out _)
                : NewFromBitmap(doc, page, copy);
            // New frame: same axes, origin moved to the crop's bottom-left (image y runs top→bottom).
            float fx = rect.Left / (float)full.Width, fy = 1 - rect.Bottom / (float)full.Height;
            float fw = rect.Width / (float)full.Width, fh = rect.Height / (float)full.Height;
            var nm = new FsMatrix(m.A * fw, m.B * fw, m.C * fh, m.D * fh, m.E + m.A * fx + m.C * fy, m.F + m.B * fx + m.D * fy);
            FPDFPageObj_SetMatrix(obj, &nm);
            FPDFPage_InsertObjectAtIndex(page, obj, (nuint)image.ObjectIndex);
            if (FPDFPage_RemoveObject(page, old) != 0) FPDFPageObj_Destroy(old);
            return true;
        });
    }

    private static IntPtr NewFromBitmap(PdfDocument doc, IntPtr page, SKBitmap bmp)
    {
        var obj = FPDFPageObj_NewImageObj(doc.Handle);
        SetBitmap(page, obj, bmp);
        return obj;
    }

    /// <summary>Rotates the placement by a multiple of 90° about its centre.</summary>
    public static void Rotate(PdfDocument doc, int pageIndex, PageImage image, int quarterTurnsClockwise)
    {
        doc.EditPage(pageIndex, "Rotate Image", page =>
        {
            var obj = Resolve(page, image);
            float l, b, r, t;
            FPDFPageObj_GetBounds(obj, &l, &b, &r, &t);
            float cx = (l + r) / 2, cy = (b + t) / 2;
            double a = -quarterTurnsClockwise * Math.PI / 2;
            double cos = Math.Round(Math.Cos(a)), sin = Math.Round(Math.Sin(a));
            FPDFPageObj_Transform(obj, 1, 0, 0, 1, -cx, -cy);
            FPDFPageObj_Transform(obj, cos, sin, -sin, cos, 0, 0);
            FPDFPageObj_Transform(obj, 1, 0, 0, 1, cx, cy);
            return true;
        });
    }

    /// <summary>Moves/resizes so the image's bounding box becomes <paramref name="target"/>.</summary>
    public static void SetBounds(PdfDocument doc, int pageIndex, PageImage image, RectF target)
    {
        doc.EditPage(pageIndex, "Resize Image", page =>
        {
            var obj = Resolve(page, image);
            float l, b, r, t;
            FPDFPageObj_GetBounds(obj, &l, &b, &r, &t);
            if (r - l <= 0 || t - b <= 0) return false;
            double sx = target.Width / (r - l), sy = target.Height / (t - b);
            FPDFPageObj_Transform(obj, 1, 0, 0, 1, -l, -b);
            FPDFPageObj_Transform(obj, sx, 0, 0, sy, 0, 0);
            FPDFPageObj_Transform(obj, 1, 0, 0, 1, target.Left, target.Bottom);
            return true;
        });
    }

    public static void Delete(PdfDocument doc, int pageIndex, PageImage image)
    {
        doc.EditPage(pageIndex, "Delete Image", page =>
        {
            var obj = Resolve(page, image);
            if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
            return true;
        });
    }

    /// <summary>Places a new image, fitted (no distortion) into <paramref name="frame"/>.</summary>
    public static void Insert(PdfDocument doc, int pageIndex, byte[] encoded, RectF frame)
    {
        doc.EditPage(pageIndex, "Insert Image", page =>
        {
            var obj = CreateImageObject(doc, page, encoded, out int pw, out int ph);
            var m = new FsMatrix(frame.Width, 0, 0, frame.Height, frame.Left, frame.Bottom);
            if (pw > 0 && ph > 0) m = FitMatrix(m, pw / (float)ph);
            FPDFPageObj_SetMatrix(obj, &m);
            FPDFPage_InsertObject(page, obj);
            return true;
        });
    }
}
