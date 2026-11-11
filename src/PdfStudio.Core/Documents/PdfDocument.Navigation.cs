using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed class OutlineItem
{
    public string Title { get; init; } = "";
    public int PageIndex { get; init; } = -1;
    /// <summary>Target y in page space (top of view), if the destination specifies one.</summary>
    public float? Y { get; init; }
    public string? Uri { get; init; }
    public List<OutlineItem> Children { get; } = new();
}

public sealed record PageLink(RectF Rect, int TargetPage, float? TargetY, string? Uri);

public sealed unsafe partial class PdfDocument
{
    /// <summary>The document outline (bookmarks), read lazily; depth- and count-limited against malformed files.</summary>
    public List<OutlineItem> GetOutline()
    {
        using var g = PdfiumGate.Enter(GatePriority.Background);
        var seen = new HashSet<IntPtr>();
        int budget = 20000;
        List<OutlineItem> Read(IntPtr parent, int depth)
        {
            var list = new List<OutlineItem>();
            if (depth > 32) return list;
            for (var bm = FPDFBookmark_GetFirstChild(_doc, parent); bm != IntPtr.Zero && budget-- > 0; bm = FPDFBookmark_GetNextSibling(_doc, bm))
            {
                if (!seen.Add(bm)) break; // cycle
                var title = PdfStrings.ReadUtf16((b, l) => FPDFBookmark_GetTitle(bm, (void*)b, new CULong((nuint)l)).Value);
                var (page, y, uri) = ResolveTarget(FPDFBookmark_GetDest(_doc, bm), FPDFBookmark_GetAction(bm));
                var item = new OutlineItem { Title = title, PageIndex = page, Y = y, Uri = uri };
                item.Children.AddRange(Read(bm, depth + 1));
                list.Add(item);
            }
            return list;
        }
        return Read(IntPtr.Zero, 0);
    }

    private (int page, float? y, string? uri) ResolveTarget(IntPtr dest, IntPtr action)
    {
        if (dest == IntPtr.Zero && action != IntPtr.Zero)
        {
            var type = (uint)FPDFAction_GetType(action).Value;
            if (type == ActionUri)
            {
                var a = action;
                var uri = PdfStrings.ReadAscii((b, l) => FPDFAction_GetURIPath(_doc, a, (void*)b, new CULong((nuint)l)).Value);
                return (-1, null, uri);
            }
            if (type == ActionGoto) dest = FPDFAction_GetDest(_doc, action);
        }
        if (dest == IntPtr.Zero) return (-1, null, null);
        int page = FPDFDest_GetDestPageIndex(_doc, dest);
        int hasX, hasY, hasZoom; float x, y, zoom;
        float? ty = FPDFDest_GetLocationInPage(dest, &hasX, &hasY, &hasZoom, &x, &y, &zoom) != 0 && hasY != 0 ? y : null;
        return (page, ty, null);
    }

    /// <summary>Clickable links on a page: link annotations plus URLs detected in the text.</summary>
    public List<PageLink> GetLinks(int pageIndex) => WithTextPage(pageIndex, (page, tp) =>
    {
        var list = new List<PageLink>();
        int pos = 0;
        IntPtr link;
        int guard = 0;
        while (guard++ < 5000 && FPDFLink_Enumerate(page, &pos, &link) != 0)
        {
            FsRectF r;
            if (FPDFLink_GetAnnotRect(link, &r) == 0) continue;
            var (tpage, ty, uri) = ResolveTarget(FPDFLink_GetDest(_doc, link), FPDFLink_GetAction(link));
            if (tpage < 0 && uri == null) continue;
            list.Add(new PageLink(new RectF(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)), tpage, ty, uri));
        }
        var web = FPDFLink_LoadWebLinks(tp);
        if (web != IntPtr.Zero)
        {
            try
            {
                int n = FPDFLink_CountWebLinks(web);
                var buf = new char[2048];
                for (int i = 0; i < n && i < 2000; i++)
                {
                    int len;
                    fixed (char* p = buf) len = FPDFLink_GetURL(web, i, p, buf.Length);
                    var url = len > 1 ? new string(buf, 0, len - 1) : "";
                    if (url.Length == 0) continue;
                    int rc = FPDFLink_CountRects(web, i);
                    for (int k = 0; k < rc; k++)
                    {
                        double l, t, r, b;
                        if (FPDFLink_GetRect(web, i, k, &l, &t, &r, &b) == 0) continue;
                        var rect = new RectF((float)l, (float)b, (float)r, (float)t);
                        if (!list.Any(x => x.Rect.Contains((rect.Left + rect.Right) / 2, (rect.Bottom + rect.Top) / 2)))
                            list.Add(new PageLink(rect, -1, null, url));
                    }
                }
            }
            finally { FPDFLink_CloseWebLinks(web); }
        }
        return list;
    });

    /// <summary>Converts a point in a page's displayed space (points, top-left origin) to PDF page space.</summary>
    public (float x, float y) DisplayToPage(int pageIndex, float dx, float dy) => WithPage(pageIndex, page =>
    {
        // Use a large virtual device for precision: 1 unit = 1/16 pt.
        var info = GetPage(pageIndex);
        int w = (int)(info.Width * 16), h = (int)(info.Height * 16);
        double px, py;
        FPDF_DeviceToPage(page, 0, 0, w, h, 0, (int)(dx * 16), (int)(dy * 16), &px, &py);
        return ((float)px, (float)py);
    });

    /// <summary>Converts PDF page space to displayed space (points, top-left origin).</summary>
    public (float x, float y) PageToDisplay(int pageIndex, float px, float py) => WithPage(pageIndex, page =>
    {
        var info = GetPage(pageIndex);
        int w = (int)(info.Width * 16), h = (int)(info.Height * 16);
        int dx, dy;
        FPDF_PageToDevice(page, 0, 0, w, h, 0, px, py, &dx, &dy);
        return (dx / 16f, dy / 16f);
    });
}
