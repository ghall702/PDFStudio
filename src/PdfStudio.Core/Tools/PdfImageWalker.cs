using System.IO.Hashing;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Tools;

/// <summary>An image placement found anywhere on a page (including inside form XObjects).</summary>
public sealed class ImageRef
{
    public int PageIndex { get; init; }
    /// <summary>Object indices from the page down through nested form XObjects to the image.</summary>
    public int[] Path { get; init; } = Array.Empty<int>();
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public string Filter { get; init; } = "";
    public int FilterCount { get; init; }
    public long RawLength { get; init; }
    public ulong Hash { get; init; }
    public RectF Bounds { get; init; }
    public bool HasTransparency { get; init; }
    public bool Nested => Path.Length > 1;
    /// <summary>Effective resolution as placed on the page.</summary>
    public double Dpi => Bounds.Width > 0.5f ? PixelWidth / (Bounds.Width / 72.0) : 0;
    public string Extension => Filter switch { "DCTDecode" when FilterCount == 1 => ".jpg", "JPXDecode" when FilterCount == 1 => ".jp2", _ => ".png" };
}

/// <summary>Enumerates image objects page by page (gate entered per page so scrolling can interleave).</summary>
public static unsafe class PdfImageWalker
{
    public static IEnumerable<ImageRef> Enumerate(PdfDocument doc, IEnumerable<int> pages, bool hashData, CancellationToken ct = default)
    {
        foreach (var p in pages)
        {
            ct.ThrowIfCancellationRequested();
            var list = doc.WithPage(p, page =>
            {
                var found = new List<ImageRef>();
                Walk(page, FPDFPage_CountObjects(page), i => FPDFPage_GetObject(page, i), new List<int>(), p, hashData, found, 0);
                return found;
            }, GatePriority.Background);
            foreach (var r in list) yield return r;
        }
    }

    private static void Walk(IntPtr page, int count, Func<int, IntPtr> get, List<int> path, int pageIndex, bool hash, List<ImageRef> found, int depth)
    {
        if (depth > 12) return;
        for (int i = 0; i < count; i++)
        {
            var obj = get(i);
            int type = FPDFPageObj_GetType(obj);
            if (type == PageObjImage)
            {
                var p = new List<int>(path) { i };
                uint w = 0, h = 0;
                FPDFImageObj_GetImagePixelSize(obj, &w, &h);
                float l, b, r, t;
                FPDFPageObj_GetBounds(obj, &l, &b, &r, &t);
                long raw = (long)FPDFImageObj_GetImageDataRaw(obj, null, new CULong(0)).Value;
                ulong hv = 0;
                if (hash && raw > 0 && raw < int.MaxValue)
                {
                    var data = ImageEditor.RawData(obj);
                    hv = XxHash64.HashToUInt64(data);
                }
                found.Add(new ImageRef
                {
                    PageIndex = pageIndex, Path = p.ToArray(), PixelWidth = (int)w, PixelHeight = (int)h,
                    Filter = ImageEditor.LastFilter(obj), FilterCount = FPDFImageObj_GetImageFilterCount(obj), RawLength = raw, Hash = hv,
                    Bounds = new RectF(l, b, r, t), HasTransparency = FPDFPageObj_HasTransparency(obj) != 0,
                });
            }
            else if (type == PageObjForm)
            {
                var form = obj;
                path.Add(i);
                Walk(page, FPDFFormObj_CountObjects(form), k => FPDFFormObj_GetObject(form, new CULong((uint)k)), path, pageIndex, hash, found, depth + 1);
                path.RemoveAt(path.Count - 1);
            }
        }
    }

    /// <summary>Resolves an object path on a loaded page (gate held).</summary>
    internal static IntPtr Resolve(IntPtr page, int[] path)
    {
        IntPtr obj = IntPtr.Zero;
        for (int d = 0; d < path.Length; d++)
        {
            obj = d == 0 ? FPDFPage_GetObject(page, path[0]) : FPDFFormObj_GetObject(obj, new CULong((uint)path[d]));
            if (obj == IntPtr.Zero) return IntPtr.Zero;
        }
        return obj;
    }
}
