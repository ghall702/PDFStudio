using PdfStudio.Core.Documents;
using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Ocr;

/// <summary>
/// Adds recognised words as invisible text (render mode 3) exactly over the scanned glyphs, so the page becomes
/// searchable/selectable/copyable while looking identical. Whole-document OCR is a single undo step.
/// </summary>
public static unsafe class SearchableLayer
{
    /// <summary>Applies results to pages (keyed by page index). Returns the number of words written.</summary>
    public static int Apply(PdfDocument doc, IReadOnlyDictionary<int, OcrPageResult> results, bool replaceExistingInvisibleText = true)
    {
        var added = new Dictionary<long, int>();
        int words = 0;
        foreach (var (pageIndex, r) in results)
        {
            int n = ApplyRaw(doc, pageIndex, r, replaceExistingInvisibleText);
            added[doc.GetPage(pageIndex).Key] = n;
            words += n;
        }
        var stored = results.ToDictionary(kv => doc.GetPage(kv.Key).Key, kv => kv.Value);
        doc.Undo.Push(new DelegateEdit("Recognize Text",
            d =>
            {
                foreach (var (key, n) in added)
                {
                    int i = d.IndexOf(key);
                    if (i < 0) continue;
                    var page = d.LoadPage(i);
                    int count = FPDFPage_CountObjects(page);
                    for (int k = 0; k < n && count - 1 - k >= 0; k++)
                    {
                        var obj = FPDFPage_GetObject(page, count - 1 - k);
                        if (FPDFPageObj_GetType(obj) == PageObjText && FPDFTextObj_GetTextRenderMode(obj) == TextRenderInvisible && FPDFPage_RemoveObject(page, obj) != 0)
                            FPDFPageObj_Destroy(obj);
                    }
                    FPDFPage_GenerateContent(page);
                    d.InvalidatePageHandles(i);
                    d.MarkContentChanged(i);
                }
            },
            d => { foreach (var (key, r) in stored) { int i = d.IndexOf(key); if (i >= 0) ApplyRaw(d, i, r, false); } }));
        return words;
    }

    private static int ApplyRaw(PdfDocument doc, int pageIndex, OcrPageResult r, bool removeOld)
    {
        using var g = PdfiumGate.Enter(GatePriority.Background);
        var page = doc.LoadPage(pageIndex);
        if (removeOld)
        {
            for (int i = FPDFPage_CountObjects(page) - 1; i >= 0; i--)
            {
                var o = FPDFPage_GetObject(page, i);
                if (FPDFPageObj_GetType(o) == PageObjText && FPDFTextObj_GetTextRenderMode(o) == TextRenderInvisible && FPDFPage_RemoveObject(page, o) != 0)
                    FPDFPageObj_Destroy(o);
            }
        }
        float pageH = FPDF_GetPageHeightF(page);
        int rot = FPDFPage_GetRotation(page);
        bool allAnsi = r.Words.All(w => FontResolver.IsWinAnsi(w.Text));
        IntPtr font = allAnsi ? doc.GetOrLoadStandardFont("Helvetica") : IntPtr.Zero;
        if (font == IntPtr.Zero)
        {
            var face = FontResolver.FindSubstitute("Arial", false, false, false, false);
            font = face != null ? doc.GetOrLoadSystemFont(face) : doc.GetOrLoadStandardFont("Helvetica");
        }
        // Undo deskew: word centres rotate back about the image centre; text gets the skew angle.
        double rad = r.SkewDegrees * Math.PI / 180, cos = Math.Cos(rad), sin = Math.Sin(rad);
        double icx = r.ImageWidth / 2.0, icy = r.ImageHeight / 2.0;
        int n = 0;
        foreach (var w in r.Words)
        {
            if (string.IsNullOrWhiteSpace(w.Text)) continue;
            double size = w.Height / r.Scale * 0.92; // cap height ≈ box height
            if (size < 1) continue;
            // Word box bottom-left in image px → rotate back → page points (y up).
            // Inverse of the deskew rotation (y-down image space).
            double bx = w.X - icx, by = w.Y + w.Height - icy;
            double rx = bx * cos + by * sin + icx, ry = -bx * sin + by * cos + icy;
            double x = rx / r.Scale, yTop = ry / r.Scale;
            double baseline = pageH - yTop + size * 0.2;
            if (rot != 0) (x, baseline) = ToUnrotated(page, rot, x, pageH - baseline);
            var obj = FPDFPageObj_CreateTextObj(doc.Handle, font, (float)size);
            fixed (char* p = w.Text + "\0") FPDFText_SetText(obj, p);
            FPDFTextObj_SetTextRenderMode(obj, TextRenderInvisible);
            float natural = TextEditor.MeasureWidth(font, (float)size, w.Text);
            double sx = natural > 0 ? (w.Width / r.Scale) / natural : 1;
            double c2 = cos, s2 = sin; // text runs at the original skew angle
            var m = new FsMatrix((float)(sx * c2), (float)(sx * s2), (float)(-s2), (float)c2, (float)x, (float)baseline);
            FPDFPageObj_SetMatrix(obj, &m);
            FPDFPage_InsertObject(page, obj);
            n++;
        }
        FPDFPage_GenerateContent(page);
        doc.InvalidatePageHandles(pageIndex);
        doc.MarkContentChanged(pageIndex);
        return n;
    }

    /// <summary>For rotated pages: display coordinates (top-left origin, points) → unrotated page space.</summary>
    private static (double x, double y) ToUnrotated(IntPtr page, int rot, double dx, double dyTop)
    {
        // Use PDFium's own mapping at 1 px = 1 pt.
        int w = (int)Math.Round(FPDF_GetPageWidthF(page)), h = (int)Math.Round(FPDF_GetPageHeightF(page));
        double px, py;
        FPDF_DeviceToPage(page, 0, 0, w, h, 0, (int)dx, (int)dyTop, &px, &py);
        return (px, py);
    }

    public static bool PageHasText(PdfDocument doc, int pageIndex)
        => doc.WithTextPage(pageIndex, (p, tp) => FPDFText_CountChars(tp) > 20, GatePriority.Background);
}
