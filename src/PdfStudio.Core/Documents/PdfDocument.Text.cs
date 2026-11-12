using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

/// <summary>A character with its box in page space (PDF units, origin bottom-left).</summary>
public readonly record struct PdfChar(char Ch, RectF Box, float FontSize, bool Generated);

public sealed record SearchHit(int PageIndex, int CharIndex, int Length, IReadOnlyList<RectF> Rects);

public sealed unsafe partial class PdfDocument
{
    /// <summary>Text inside a rectangle (page space).</summary>
    public string GetTextInRect(int pageIndex, RectF r, GatePriority priority = GatePriority.Background)
        => WithTextPage(pageIndex, (page, tp) =>
        {
            int n = FPDFText_GetBoundedText(tp, r.Left, r.Top, r.Right, r.Bottom, null, 0);
            if (n <= 0) return "";
            var buf = new char[n + 1];
            fixed (char* p = buf) n = FPDFText_GetBoundedText(tp, r.Left, r.Top, r.Right, r.Bottom, p, buf.Length);
            return new string(buf, 0, Math.Max(0, n)).TrimEnd('\0').Trim();
        }, priority);

    /// <summary>Plain text of a page in reading order as PDFium extracts it.</summary>
    public string GetPageText(int index, GatePriority priority = GatePriority.Background)
        => WithTextPage(index, (page, tp) => ReadAllText(tp), priority);

    internal static string ReadAllText(IntPtr tp)
    {
        int n = FPDFText_CountChars(tp);
        if (n <= 0) return "";
        var buf = new char[n + 1];
        fixed (char* p = buf) FPDFText_GetText(tp, 0, n, p);
        return new string(buf, 0, n).Replace("\0", "").Replace("\r\n", "\n");
    }

    public IReadOnlyList<PdfChar> GetChars(int index, GatePriority priority = GatePriority.Interactive)
        => WithTextPage(index, (page, tp) =>
        {
            int n = FPDFText_CountChars(tp);
            var list = new List<PdfChar>(n);
            for (int i = 0; i < n; i++)
            {
                FsRectF r;
                FPDFText_GetLooseCharBox(tp, i, &r);
                list.Add(new PdfChar((char)FPDFText_GetUnicode(tp, i), new RectF(r.Left, r.Bottom, r.Right, r.Top),
                    (float)FPDFText_GetFontSize(tp, i), FPDFText_IsGenerated(tp, i) == 1));
            }
            return (IReadOnlyList<PdfChar>)list;
        }, priority);

    public int CharIndexAt(int pageIndex, float x, float y, float tolerance = 4)
        => WithTextPage(pageIndex, (page, tp) => FPDFText_GetCharIndexAtPos(tp, x, y, tolerance, tolerance));

    /// <summary>Selection rectangles for chars [start, start+count) (merged per line by PDFium).</summary>
    public IReadOnlyList<RectF> GetTextRects(int pageIndex, int start, int count)
        => WithTextPage(pageIndex, (page, tp) => TextRects(tp, start, count));

    private static IReadOnlyList<RectF> TextRects(IntPtr tp, int start, int count)
    {
        int n = FPDFText_CountRects(tp, start, count);
        var list = new List<RectF>(Math.Max(0, n));
        for (int i = 0; i < n; i++)
        {
            double l, t, r, b;
            if (FPDFText_GetRect(tp, i, &l, &t, &r, &b) != 0) list.Add(new RectF((float)l, (float)b, (float)r, (float)t));
        }
        return list;
    }

    public string GetText(int pageIndex, int start, int count)
        => WithTextPage(pageIndex, (page, tp) =>
        {
            if (count <= 0) return "";
            var buf = new char[count + 1];
            fixed (char* p = buf) FPDFText_GetText(tp, start, count, p);
            return new string(buf, 0, count).Replace("\0", "");
        });

    /// <summary>Finds all matches on one page (cancellable callers loop pages on a background priority).</summary>
    public List<SearchHit> Search(int pageIndex, string query, bool matchCase = false, bool wholeWord = false, GatePriority priority = GatePriority.Background)
        => WithTextPage(pageIndex, (page, tp) =>
        {
            var hits = new List<SearchHit>();
            if (string.IsNullOrEmpty(query)) return hits;
            uint flags = (matchCase ? MatchCase : 0) | (wholeWord ? MatchWholeWord : 0);
            IntPtr h;
            fixed (char* q = query + "\0") h = FPDFText_FindStart(tp, q, new CULong(flags), 0);
            if (h == IntPtr.Zero) return hits;
            try
            {
                while (FPDFText_FindNext(h) != 0)
                {
                    int s = FPDFText_GetSchResultIndex(h), c = FPDFText_GetSchCount(h);
                    hits.Add(new SearchHit(pageIndex, s, c, TextRects(tp, s, c)));
                    if (hits.Count > 5000) break;
                }
            }
            finally { FPDFText_FindClose(h); }
            return hits;
        }, priority);
}
