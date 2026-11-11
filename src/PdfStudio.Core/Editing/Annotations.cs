using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Editing;

public enum MarkupKind { Highlight, Underline, StrikeOut, Squiggly }
public enum ShapeAnnotKind { Square, Circle, Line }

public sealed record AnnotationInfo(int Index, int Subtype, RectF Rect, string Contents, string Author, (byte R, byte G, byte B, byte A) Color)
{
    public string Kind => Subtype switch
    {
        AnnotText => "Note", AnnotLink => "Link", AnnotFreeText => "Text box", AnnotLine => "Line", AnnotSquare => "Rectangle", AnnotCircle => "Ellipse",
        AnnotHighlight => "Highlight", AnnotUnderline => "Underline", AnnotSquiggly => "Squiggly", AnnotStrikeOut => "Strikethrough",
        AnnotStamp => "Stamp", AnnotInk => "Drawing", AnnotWidget => "Form field", AnnotPopup => "Popup", AnnotCaret => "Insert", _ => "Annotation",
    };
}

/// <summary>
/// Standard PDF annotations (so they stay editable in other PDF apps). PDFium generates appearance streams for the
/// common types; each operation is one undo step.
/// </summary>
public static unsafe class AnnotationEditor
{
    public static string DefaultAuthor { get; set; } = Environment.UserName;

    public static List<AnnotationInfo> List(PdfDocument doc, int pageIndex) => doc.WithPage(pageIndex, page =>
    {
        var list = new List<AnnotationInfo>();
        int n = FPDFPage_GetAnnotCount(page);
        for (int i = 0; i < n; i++)
        {
            var a = FPDFPage_GetAnnot(page, i);
            if (a == IntPtr.Zero) continue;
            try
            {
                FsRectF r; FPDFAnnot_GetRect(a, &r);
                uint cr = 0, cg = 0, cb = 0, ca = 0;
                FPDFAnnot_GetColor(a, AnnotColor, &cr, &cg, &cb, &ca);
                list.Add(new AnnotationInfo(i, FPDFAnnot_GetSubtype(a), new RectF(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)),
                    GetString(a, "Contents"), GetString(a, "T"), ((byte)cr, (byte)cg, (byte)cb, (byte)ca)));
            }
            finally { FPDFPage_CloseAnnot(a); }
        }
        return list;
    });

    internal static string GetString(IntPtr annot, string key)
    {
        var k = PdfStrings.Utf8Z(key);
        fixed (byte* pk = k)
        {
            var len = FPDFAnnot_GetStringValue(annot, pk, null, new CULong(0)).Value;
            if (len <= 2) return "";
            var buf = new char[len / 2];
            fixed (char* p = buf) FPDFAnnot_GetStringValue(annot, pk, p, new CULong((nuint)len));
            return new string(buf, 0, (int)(len / 2) - 1);
        }
    }

    internal static void SetString(IntPtr annot, string key, string value)
    {
        var k = PdfStrings.Utf8Z(key);
        fixed (byte* pk = k) fixed (char* pv = value + "\0") FPDFAnnot_SetStringValue(annot, pk, pv);
    }

    private static void Common(IntPtr a, (byte R, byte G, byte B) c, byte alpha, string? contents)
    {
        FPDFAnnot_SetColor(a, AnnotColor, c.R, c.G, c.B, alpha);
        FPDFAnnot_SetFlags(a, AnnotFlagPrint);
        SetString(a, "T", DefaultAuthor);
        SetString(a, "M", "D:" + DateTime.Now.ToString("yyyyMMddHHmmss"));
        if (!string.IsNullOrEmpty(contents)) SetString(a, "Contents", contents);
    }

    /// <summary>Text markup over selection rectangles (one quad per line).</summary>
    public static void AddMarkup(PdfDocument doc, int pageIndex, MarkupKind kind, IReadOnlyList<RectF> rects, (byte R, byte G, byte B) color, string? note = null)
    {
        if (rects.Count == 0) return;
        int subtype = kind switch { MarkupKind.Underline => AnnotUnderline, MarkupKind.StrikeOut => AnnotStrikeOut, MarkupKind.Squiggly => AnnotSquiggly, _ => AnnotHighlight };
        doc.EditPage(pageIndex, kind.ToString(), page =>
        {
            var a = FPDFPage_CreateAnnot(page, subtype);
            if (a == IntPtr.Zero) return false;
            try
            {
                Common(a, color, kind == MarkupKind.Highlight ? (byte)140 : (byte)255, note);
                var bounds = rects.Aggregate((x, y) => x.Union(y));
                foreach (var r in rects)
                {
                    var q = new FsQuadPointsF { X1 = r.Left, Y1 = r.Top, X2 = r.Right, Y2 = r.Top, X3 = r.Left, Y3 = r.Bottom, X4 = r.Right, Y4 = r.Bottom };
                    FPDFAnnot_AppendAttachmentPoints(a, &q);
                }
                var rect = new FsRectF(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                FPDFAnnot_SetRect(a, &rect);
                return true;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    /// <summary>Freehand drawing (ink). Strokes are page-space points.</summary>
    public static void AddInk(PdfDocument doc, int pageIndex, IReadOnlyList<IReadOnlyList<(float x, float y)>> strokes, (byte R, byte G, byte B) color, float width, byte alpha = 255)
    {
        doc.EditPage(pageIndex, "Draw", page =>
        {
            var a = FPDFPage_CreateAnnot(page, AnnotInk);
            if (a == IntPtr.Zero) return false;
            try
            {
                Common(a, color, alpha, null);
                FPDFAnnot_SetBorder(a, 0, 0, width);
                float l = float.MaxValue, b = float.MaxValue, r = float.MinValue, t = float.MinValue;
                foreach (var s in strokes)
                {
                    var pts = s.Select(p => new FsPointF(p.x, p.y)).ToArray();
                    foreach (var p in pts) { l = Math.Min(l, p.X); r = Math.Max(r, p.X); b = Math.Min(b, p.Y); t = Math.Max(t, p.Y); }
                    fixed (FsPointF* pp = pts) FPDFAnnot_AddInkStroke(a, pp, (nuint)pts.Length);
                }
                var rect = new FsRectF(l - width, t + width, r + width, b - width);
                FPDFAnnot_SetRect(a, &rect);
                return true;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    /// <summary>Sticky note (comment) at a point.</summary>
    public static void AddNote(PdfDocument doc, int pageIndex, float x, float y, string text, (byte R, byte G, byte B)? color = null)
    {
        doc.EditPage(pageIndex, "Add Comment", page =>
        {
            var a = FPDFPage_CreateAnnot(page, AnnotText);
            try
            {
                Common(a, color ?? ((byte)255, (byte)205, (byte)40), 255, text);
                var rect = new FsRectF(x, y + 20, x + 20, y);
                FPDFAnnot_SetRect(a, &rect);
                return true;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    /// <summary>Visible text box annotation (FreeText).</summary>
    public static void AddFreeText(PdfDocument doc, int pageIndex, RectF rect, string text, float fontSize = 12, (byte R, byte G, byte B)? color = null)
    {
        doc.EditPage(pageIndex, "Add Text Box", page =>
        {
            var a = FPDFPage_CreateAnnot(page, AnnotFreeText);
            try
            {
                var c = color ?? ((byte)0, (byte)0, (byte)0);
                Common(a, ((byte)255, (byte)255, (byte)255), 0, text);
                SetString(a, "DA", $"/Helv {fontSize:0.#} Tf {c.R / 255.0:0.###} {c.G / 255.0:0.###} {c.B / 255.0:0.###} rg");
                var r = new FsRectF(rect.Left, rect.Top, rect.Right, rect.Bottom);
                FPDFAnnot_SetRect(a, &r);
                FPDFAnnot_SetBorder(a, 0, 0, 0);
                return true;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    public static void AddShape(PdfDocument doc, int pageIndex, ShapeAnnotKind kind, RectF rect, (byte R, byte G, byte B) stroke, float width, (byte R, byte G, byte B)? fill = null)
    {
        doc.EditPage(pageIndex, "Add Shape", page =>
        {
            if (kind == ShapeAnnotKind.Line)
            {
                // A line drawn as a 2-point ink stroke keeps a generated appearance in every viewer.
                var a = FPDFPage_CreateAnnot(page, AnnotInk);
                try
                {
                    Common(a, stroke, 255, null);
                    FPDFAnnot_SetBorder(a, 0, 0, width);
                    var pts = new[] { new FsPointF(rect.Left, rect.Bottom), new FsPointF(rect.Right, rect.Top) };
                    fixed (FsPointF* pp = pts) FPDFAnnot_AddInkStroke(a, pp, 2);
                    var r = new FsRectF(Math.Min(rect.Left, rect.Right) - width, Math.Max(rect.Top, rect.Bottom) + width, Math.Max(rect.Left, rect.Right) + width, Math.Min(rect.Top, rect.Bottom) - width);
                    FPDFAnnot_SetRect(a, &r);
                }
                finally { FPDFPage_CloseAnnot(a); }
                return true;
            }
            var s = FPDFPage_CreateAnnot(page, kind == ShapeAnnotKind.Circle ? AnnotCircle : AnnotSquare);
            try
            {
                Common(s, stroke, 255, null);
                if (fill is { } f) FPDFAnnot_SetColor(s, AnnotInteriorColor, f.R, f.G, f.B, 255);
                FPDFAnnot_SetBorder(s, 0, 0, width);
                var r = new FsRectF(rect.Left, rect.Top, rect.Right, rect.Bottom);
                FPDFAnnot_SetRect(s, &r);
            }
            finally { FPDFPage_CloseAnnot(s); }
            return true;
        });
    }

    /// <summary>Stamp annotation showing an image (signature, "Approved" stamp…), resizable/movable in other apps.</summary>
    public static void AddImageStamp(PdfDocument doc, int pageIndex, RectF rect, byte[] image, string? title = null)
    {
        doc.EditPage(pageIndex, "Add Stamp", page =>
        {
            var a = FPDFPage_CreateAnnot(page, AnnotStamp);
            try
            {
                Common(a, ((byte)0, (byte)0, (byte)0), 255, title);
                var r = new FsRectF(rect.Left, rect.Top, rect.Right, rect.Bottom);
                FPDFAnnot_SetRect(a, &r);
                var obj = ImageEditor.CreateImageObject(doc, page, image, out int pw, out int ph);
                var m = new FsMatrix(rect.Width, 0, 0, rect.Height, rect.Left, rect.Bottom);
                if (pw > 0 && ph > 0) m = ImageEditor.FitMatrix(m, pw / (float)ph);
                FPDFPageObj_SetMatrix(obj, &m);
                return FPDFAnnot_AppendObject(a, obj) != 0;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    /// <summary>Hyperlink area (URL or page in this document).</summary>
    public static void AddLink(PdfDocument doc, int pageIndex, RectF rect, string uri)
    {
        doc.EditPage(pageIndex, "Add Link", page =>
        {
            var a = FPDFPage_CreateAnnot(page, AnnotLink);
            try
            {
                var r = new FsRectF(rect.Left, rect.Top, rect.Right, rect.Bottom);
                FPDFAnnot_SetRect(a, &r);
                FPDFAnnot_SetBorder(a, 0, 0, 0);
                var u = PdfStrings.Utf8Z(uri);
                fixed (byte* pu = u) return FPDFAnnot_SetURI(a, pu) != 0;
            }
            finally { FPDFPage_CloseAnnot(a); }
        });
    }

    /// <summary>Redline: strike the original wording in red and attach the replacement as a review comment.</summary>
    public static void AddRedline(PdfDocument doc, int pageIndex, IReadOnlyList<RectF> rects, string? replacement)
        => AddMarkup(doc, pageIndex, MarkupKind.StrikeOut, rects, ((byte)220, (byte)38, (byte)38), string.IsNullOrWhiteSpace(replacement) ? "Delete" : "Replace with: " + replacement);

    public static void Delete(PdfDocument doc, int pageIndex, int annotIndex)
        => doc.EditPage(pageIndex, "Delete Annotation", page => FPDFPage_RemoveAnnot(page, annotIndex) != 0);

    public static void SetContents(PdfDocument doc, int pageIndex, int annotIndex, string text)
        => doc.EditPage(pageIndex, "Edit Comment", page =>
        {
            var a = FPDFPage_GetAnnot(page, annotIndex);
            if (a == IntPtr.Zero) return false;
            try { SetString(a, "Contents", text); return true; } finally { FPDFPage_CloseAnnot(a); }
        });
}
