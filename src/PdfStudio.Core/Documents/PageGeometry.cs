using System.Collections.Concurrent;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

/// <summary>
/// Crop box + rotation of a page; converts between displayed coordinates (points, origin top-left, rotation applied)
/// and PDF user space without touching PDFium, so pointer interaction never waits for the render thread.
/// </summary>
public readonly record struct PageGeometry(float Left, float Bottom, float Right, float Top, int Rotation)
{
    public float DisplayWidth => Rotation % 2 == 1 ? Top - Bottom : Right - Left;
    public float DisplayHeight => Rotation % 2 == 1 ? Right - Left : Top - Bottom;

    public (float x, float y) ToPdf(float dx, float dy) => Rotation switch
    {
        1 => (Left + dy, Bottom + dx),
        2 => (Right - dx, Bottom + dy),
        3 => (Right - dy, Top - dx),
        _ => (Left + dx, Top - dy),
    };

    public (float dx, float dy) ToDisplay(float x, float y) => Rotation switch
    {
        1 => (y - Bottom, x - Left),
        2 => (Right - x, y - Bottom),
        3 => (Top - y, Right - x),
        _ => (x - Left, Top - y),
    };

    /// <summary>A PDF-space rectangle as a displayed rectangle (x, y, w, h; top-left origin).</summary>
    public (float x, float y, float w, float h) ToDisplay(Editing.RectF r)
    {
        var a = ToDisplay(r.Left, r.Bottom); var b = ToDisplay(r.Right, r.Top);
        return (Math.Min(a.dx, b.dx), Math.Min(a.dy, b.dy), Math.Abs(b.dx - a.dx), Math.Abs(b.dy - a.dy));
    }

    public Editing.RectF ToPdf(float x, float y, float w, float h)
    {
        var a = ToPdf(x, y); var b = ToPdf(x + w, y + h);
        return new Editing.RectF(Math.Min(a.x, b.x), Math.Min(a.y, b.y), Math.Max(a.x, b.x), Math.Max(a.y, b.y));
    }
}

public sealed unsafe partial class PdfDocument
{
    private readonly ConcurrentDictionary<(long, int), PageGeometry> _geometry = new();

    public PageGeometry GetGeometry(int index, GatePriority priority = GatePriority.Interactive)
    {
        var p = GetPage(index);
        if (_geometry.TryGetValue((p.Key, p.Version), out var g)) return g;
        g = WithPage(index, page =>
        {
            float l, b, r, t;
            if (FPDFPage_GetCropBox(page, &l, &b, &r, &t) == 0 && FPDFPage_GetMediaBox(page, &l, &b, &r, &t) == 0)
            { l = 0; b = 0; r = FPDF_GetPageWidthF(page); t = FPDF_GetPageHeightF(page); }
            // Crop box is clipped to the media box, as viewers do.
            float ml, mb, mr, mt;
            if (FPDFPage_GetMediaBox(page, &ml, &mb, &mr, &mt) != 0)
            { l = Math.Max(l, Math.Min(ml, mr)); b = Math.Max(b, Math.Min(mb, mt)); r = Math.Min(r, Math.Max(ml, mr)); t = Math.Min(t, Math.Max(mb, mt)); }
            return new PageGeometry(Math.Min(l, r), Math.Min(b, t), Math.Max(l, r), Math.Max(b, t), ((FPDFPage_GetRotation(page) % 4) + 4) % 4);
        }, priority);
        _geometry[(p.Key, p.Version)] = g;
        return g;
    }
}

public sealed unsafe partial class PdfDocument
{
    private string?[]? _labels;
    private int _labelsLoading;

    /// <summary>Page label ("iv", "A-3") if the PDF defines one; loaded once in the background, null until then.</summary>
    public string? GetPageLabelCached(int index)
    {
        var l = _labels;
        if (l != null && l.Length == PageCount) return index < l.Length ? l[index] : null;
        if (Interlocked.Exchange(ref _labelsLoading, 1) == 0)
            Task.Run(() =>
            {
                try
                {
                    int n = PageCount;
                    var arr = new string?[n];
                    using (PdfiumGate.Enter(GatePriority.Background))
                        for (int i = 0; i < n && !_disposed; i++)
                        {
                            var s = PdfStrings.ReadUtf16((b, len) => FPDF_GetPageLabel(_doc, i, (void*)b, new CULong((nuint)len)).Value);
                            arr[i] = s.Length == 0 ? null : s;
                        }
                    _labels = arr;
                }
                catch { }
                finally { Interlocked.Exchange(ref _labelsLoading, 0); }
            });
        return null;
    }
}
