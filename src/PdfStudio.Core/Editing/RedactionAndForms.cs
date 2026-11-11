using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using SkiaSharp;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Editing;

public sealed record RedactionOptions
{
    public (byte R, byte G, byte B) Fill { get; init; } = (0, 0, 0);
    /// <summary>Also remove vector graphics crossing the area (not just those fully inside).</summary>
    public bool RemoveIntersectingGraphics { get; init; } = true;
}

public sealed record RedactionResult(int TextObjectsChanged, int ImagesRedacted, int GraphicsRemoved, int AnnotationsRemoved, int NestedObjectsRasterized, bool Verified, string? Warning);

/// <summary>
/// True redaction: the characters, image pixels, vector graphics and annotations under the marked areas are removed
/// from the file (not just covered), then the area is filled. Afterwards the page is checked: no extractable
/// characters may remain inside the areas.
/// </summary>
public static unsafe class Redactor
{
    public static RedactionResult Redact(PdfDocument doc, int pageIndex, IReadOnlyList<RectF> areas, RedactionOptions? o = null)
    {
        o ??= new RedactionOptions();
        RedactionResult result = new(0, 0, 0, 0, 0, false, null);
        doc.EditPage(pageIndex, "Redact", page =>
        {
            int textChanged = 0, images = 0, graphics = 0, annots = 0, nested = 0;
            bool Hit(RectF r) => areas.Any(a => a.Intersects(r));
            bool Inside(RectF r) => areas.Any(a => r.Left >= a.Left && r.Right <= a.Right && r.Bottom >= a.Bottom && r.Top <= a.Top);

            // 1. Text: rebuild partially covered text objects from the characters outside the areas.
            var tp = FPDFText_LoadPage(page);
            try
            {
                int n = FPDFText_CountChars(tp);
                var byObj = new Dictionary<IntPtr, List<(int idx, bool keep)>>();
                for (int i = 0; i < n; i++)
                {
                    var obj = FPDFText_GetTextObject(tp, i);
                    if (obj == IntPtr.Zero) continue;
                    double l, r, b, t;
                    FPDFText_GetCharBox(tp, i, &l, &r, &b, &t);
                    FsRectF loose; FPDFText_GetLooseCharBox(tp, i, &loose);
                    var box = new RectF((float)Math.Min(l, loose.Left), (float)Math.Min(b, loose.Bottom), (float)Math.Max(r, loose.Right), (float)Math.Max(t, loose.Top));
                    if (!byObj.TryGetValue(obj, out var list)) byObj[obj] = list = new();
                    list.Add((i, !Hit(box)));
                }
                foreach (var (obj, chars) in byObj)
                {
                    if (chars.All(c => c.keep)) continue;
                    textChanged++;
                    var font = FPDFTextObj_GetFont(obj);
                    float size; FPDFTextObj_GetFontSize(obj, &size);
                    FsMatrix m; FPDFPageObj_GetMatrix(obj, &m);
                    uint cr = 0, cg = 0, cb = 0, ca = 255; FPDFPageObj_GetFillColor(obj, &cr, &cg, &cb, &ca);
                    int mode = FPDFTextObj_GetTextRenderMode(obj);
                    // Runs of kept characters, each re-created at its own origin.
                    var runs = new List<List<int>>();
                    foreach (var c in chars)
                    {
                        if (!c.keep) { if (runs.Count > 0 && runs[^1].Count > 0) runs.Add(new()); continue; }
                        if (runs.Count == 0) runs.Add(new());
                        runs[^1].Add(c.idx);
                    }
                    int at = IndexOf(page, obj);
                    foreach (var run in runs.Where(r => r.Count > 0))
                    {
                        var text = new string(run.Select(i => (char)FPDFText_GetUnicode(tp, i)).ToArray());
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        double ox, oy; FPDFText_GetCharOrigin(tp, run[0], &ox, &oy);
                        var nobj = FPDFPageObj_CreateTextObj(doc.Handle, font, size);
                        fixed (char* p = text + "\0") FPDFText_SetText(nobj, p);
                        var nm = new FsMatrix(m.A, m.B, m.C, m.D, (float)ox, (float)oy);
                        FPDFPageObj_SetMatrix(nobj, &nm);
                        FPDFPageObj_SetFillColor(nobj, cr, cg, cb, ca);
                        if (mode != TextRenderFill) FPDFTextObj_SetTextRenderMode(nobj, mode);
                        FPDFPage_InsertObjectAtIndex(page, nobj, (nuint)Math.Max(0, at));
                        at++;
                    }
                    if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
                }
            }
            finally { FPDFText_ClosePage(tp); }

            // 2. Images, graphics and nested forms.
            for (int i = FPDFPage_CountObjects(page) - 1; i >= 0; i--)
            {
                var obj = FPDFPage_GetObject(page, i);
                float l, b, r, t;
                if (FPDFPageObj_GetBounds(obj, &l, &b, &r, &t) == 0) continue;
                var bounds = new RectF(l, b, r, t);
                if (!Hit(bounds)) continue;
                switch (FPDFPageObj_GetType(obj))
                {
                    case PageObjImage:
                        if (Inside(bounds)) { if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj); }
                        else BlackOutImage(doc, page, obj, i, areas, o.Fill);
                        images++;
                        break;
                    case PageObjPath:
                    case PageObjShading:
                        if (Inside(bounds) || o.RemoveIntersectingGraphics) { if (FPDFPage_RemoveObject(page, obj) != 0) { FPDFPageObj_Destroy(obj); graphics++; } }
                        break;
                    case PageObjForm:
                        // Content nested in a form XObject can't be edited safely: rasterise that object at 300 dpi with the areas filled.
                        RasterizeObject(doc, page, obj, i, bounds, areas, o.Fill);
                        nested++;
                        break;
                }
            }

            // 3. Annotations (links, comments, widgets) touching the areas.
            for (int i = FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--)
            {
                var a = FPDFPage_GetAnnot(page, i);
                FsRectF ar; FPDFAnnot_GetRect(a, &ar);
                FPDFPage_CloseAnnot(a);
                if (Hit(new RectF(Math.Min(ar.Left, ar.Right), Math.Min(ar.Bottom, ar.Top), Math.Max(ar.Left, ar.Right), Math.Max(ar.Bottom, ar.Top))) && FPDFPage_RemoveAnnot(page, i) != 0) annots++;
            }

            // 4. Fill the areas.
            foreach (var a in areas)
            {
                var rect = FPDFPageObj_CreateNewRect(a.Left, a.Bottom, a.Width, a.Height);
                FPDFPageObj_SetFillColor(rect, o.Fill.R, o.Fill.G, o.Fill.B, 255);
                FPDFPath_SetDrawMode(rect, FillWinding, 0);
                FPDFPage_InsertObject(page, rect);
            }
            result = new RedactionResult(textChanged, images, graphics, annots, nested, false, null);
            return true;
        });
        // 5. Verify nothing extractable remains inside.
        var chars = doc.GetChars(pageIndex, GatePriority.Background);
        var leaked = chars.Where(c => !c.Generated && !char.IsWhiteSpace(c.Ch) && areas.Any(a => a.Contains((c.Box.Left + c.Box.Right) / 2, (c.Box.Bottom + c.Box.Top) / 2))).ToList();
        return result with
        {
            Verified = leaked.Count == 0,
            Warning = leaked.Count == 0 ? null : $"{leaked.Count} characters could not be removed from the marked area. Use “Redact by flattening the page” for this page.",
        };
    }

    private static int IndexOf(IntPtr page, IntPtr obj)
    {
        int n = FPDFPage_CountObjects(page);
        for (int i = 0; i < n; i++) if (FPDFPage_GetObject(page, i) == obj) return i;
        return n;
    }

    private static void BlackOutImage(PdfDocument doc, IntPtr page, IntPtr obj, int index, IReadOnlyList<RectF> areas, (byte R, byte G, byte B) fill)
    {
        using var bmp = ImageEditor.ToSkBitmap(doc.Handle, page, obj, rendered: true);
        if (bmp == null) { if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj); return; }
        FsMatrix m0; FPDFPageObj_GetMatrix(obj, &m0);
        var m = m0;
        // Page → unit image space via the inverse matrix, then to pixels (image row 0 = top).
        double det = m.A * m.D - m.B * m.C;
        if (Math.Abs(det) < 1e-9) return;
        using (var c = new SKCanvas(bmp))
        using (var paint = new SKPaint { Color = new SKColor(fill.R, fill.G, fill.B), BlendMode = SKBlendMode.Src })
        {
            foreach (var a in areas)
            {
                var pts = new[] { (a.Left, a.Bottom), (a.Right, a.Bottom), (a.Left, a.Top), (a.Right, a.Top) }.Select(p =>
                {
                    double x = p.Item1 - m.E, y = p.Item2 - m.F;
                    double u = (m.D * x - m.C * y) / det, v = (-m.B * x + m.A * y) / det;
                    return (px: (float)(u * bmp.Width), py: (float)((1 - v) * bmp.Height));
                }).ToArray();
                c.DrawRect(SKRect.Create(pts.Min(p => p.px) - 1, pts.Min(p => p.py) - 1, pts.Max(p => p.px) - pts.Min(p => p.px) + 2, pts.Max(p => p.py) - pts.Min(p => p.py) + 2), paint);
            }
        }
        var nobj = FPDFPageObj_NewImageObj(doc.Handle);
        ImageEditor.SetBitmap(page, nobj, bmp);
        FPDFPageObj_SetMatrix(nobj, &m0);
        FPDFPage_InsertObjectAtIndex(page, nobj, (nuint)index);
        if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
    }

    private static void RasterizeObject(PdfDocument doc, IntPtr page, IntPtr obj, int index, RectF bounds, IReadOnlyList<RectF> areas, (byte R, byte G, byte B) fill)
    {
        // Practical approach: remove the nested object and paint the page area it covered (outside the redaction)
        // from a 300-dpi render of the current page, so nothing under the areas survives.
        double scale = 300 / 72.0;
        int pw = Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)), ph = Math.Max(1, (int)Math.Ceiling(bounds.Height * scale));
        float pageH = FPDF_GetPageHeightF(page), pageW = FPDF_GetPageWidthF(page);
        using var bmp = new SKBitmap(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var fb = FPDFBitmap_CreateEx(pw, ph, BitmapBgra, (void*)bmp.GetPixels(), bmp.RowBytes);
        FPDFBitmap_FillRect(fb, 0, 0, pw, ph, new CULong(0x00000000));
        int fullW = (int)(pageW * scale), fullH = (int)(pageH * scale);
        FPDF_RenderPageBitmap(fb, page, -(int)(bounds.Left * scale), -(int)((pageH - bounds.Top) * scale), fullW, fullH, 0, FlagAnnot);
        FPDFBitmap_Destroy(fb);
        using (var c = new SKCanvas(bmp))
        using (var paint = new SKPaint { Color = new SKColor(fill.R, fill.G, fill.B) })
            foreach (var a in areas)
                c.DrawRect(SKRect.Create((float)((a.Left - bounds.Left) * scale), (float)((bounds.Top - a.Top) * scale), (float)(a.Width * scale), (float)(a.Height * scale)), paint);
        var img = FPDFPageObj_NewImageObj(doc.Handle);
        ImageEditor.SetBitmap(page, img, bmp);
        var m = new FsMatrix(bounds.Width, 0, 0, bounds.Height, bounds.Left, bounds.Bottom);
        FPDFPageObj_SetMatrix(img, &m);
        FPDFPage_InsertObjectAtIndex(page, img, (nuint)index);
        if (FPDFPage_RemoveObject(page, obj) != 0) FPDFPageObj_Destroy(obj);
    }

    /// <summary>Maximum-assurance redaction: the page becomes an image (text elsewhere on it is no longer selectable).</summary>
    public static void RedactByFlattening(PdfDocument doc, int pageIndex, IReadOnlyList<RectF> areas, int dpi = 300, (byte R, byte G, byte B)? fillColor = null)
    {
        var fill = fillColor ?? ((byte)0, (byte)0, (byte)0);
        doc.EditPage(pageIndex, "Redact (flatten page)", page =>
        {
            float w = FPDF_GetPageWidthF(page), h = FPDF_GetPageHeightF(page);
            double s = dpi / 72.0;
            int pw = (int)(w * s), ph = (int)(h * s);
            using var bmp = new SKBitmap(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            var fb = FPDFBitmap_CreateEx(pw, ph, BitmapBgra, (void*)bmp.GetPixels(), bmp.RowBytes);
            FPDFBitmap_FillRect(fb, 0, 0, pw, ph, new CULong(0xFFFFFFFF));
            FPDF_RenderPageBitmap(fb, page, 0, 0, pw, ph, 0, FlagAnnot | FlagPrinting);
            FPDFBitmap_Destroy(fb);
            using (var c = new SKCanvas(bmp))
            using (var paint = new SKPaint { Color = new SKColor(fill.R, fill.G, fill.B) })
                foreach (var a in areas)
                {
                    int x1, y1, x2, y2;
                    FPDF_PageToDevice(page, 0, 0, pw, ph, 0, a.Left, a.Top, &x1, &y1);
                    FPDF_PageToDevice(page, 0, 0, pw, ph, 0, a.Right, a.Bottom, &x2, &y2);
                    c.DrawRect(SKRect.Create(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1)), paint);
                }
            for (int i = FPDFPage_CountObjects(page) - 1; i >= 0; i--) { var o = FPDFPage_GetObject(page, i); if (FPDFPage_RemoveObject(page, o) != 0) FPDFPageObj_Destroy(o); }
            for (int i = FPDFPage_GetAnnotCount(page) - 1; i >= 0; i--) FPDFPage_RemoveAnnot(page, i);
            var jpg = ImageEditor.Encode(bmp, SKEncodedImageFormat.Jpeg, 90);
            var img = ImageEditor.CreateImageObject(doc, page, jpg, out _, out _);
            // The render is in display orientation: make the page unrotated with the displayed size.
            FPDFPage_SetRotation(page, 0);
            FPDFPage_SetMediaBox(page, 0, 0, w, h);
            FPDFPage_SetCropBox(page, 0, 0, w, h);
            var m = new FsMatrix(w, 0, 0, h, 0, 0);
            FPDFPageObj_SetMatrix(img, &m);
            FPDFPage_InsertObject(page, img);
            return true;
        });
    }
}

public sealed record FormField(int AnnotIndex, string Name, int Type, string Value, RectF Rect, bool Checked, IReadOnlyList<string> Options, int SelectedIndex, bool ReadOnly, bool Multiline)
{
    public string TypeName => Type switch
    {
        FormFieldTextField => "Text", FormFieldCheckBox => "Check box", FormFieldRadioButton => "Radio button", FormFieldComboBox => "Drop-down",
        FormFieldListBox => "List", FormFieldPushButton => "Button", FormFieldSignature => "Signature", _ => "Field",
    };
}

/// <summary>Interactive AcroForm filling through PDFium's form engine (appearances are regenerated as you type).</summary>
public static unsafe class FormFiller
{
    public static List<FormField> GetFields(PdfDocument doc, int pageIndex)
    {
        if (doc.FormHandle == IntPtr.Zero) return new();
        return doc.WithPage(pageIndex, page =>
        {
            var list = new List<FormField>();
            var form = doc.FormHandle;
            int n = FPDFPage_GetAnnotCount(page);
            for (int i = 0; i < n; i++)
            {
                var a = FPDFPage_GetAnnot(page, i);
                if (a == IntPtr.Zero) continue;
                try
                {
                    if (FPDFAnnot_GetSubtype(a) != AnnotWidget) continue;
                    int type = FPDFAnnot_GetFormFieldType(form, a);
                    FsRectF r; FPDFAnnot_GetRect(a, &r);
                    var opts = new List<string>();
                    int sel = -1;
                    if (type is FormFieldComboBox or FormFieldListBox)
                    {
                        int oc = FPDFAnnot_GetOptionCount(form, a);
                        for (int k = 0; k < oc; k++)
                        {
                            opts.Add(Read((b, l) => FPDFAnnot_GetOptionLabel(form, a, k, b, l)));
                            if (FPDFAnnot_IsOptionSelected(form, a, k) != 0) sel = k;
                        }
                    }
                    int flags = FPDFAnnot_GetFormFieldFlags(form, a);
                    list.Add(new FormField(i, Read((b, l) => FPDFAnnot_GetFormFieldName(form, a, b, l)), type, Read((b, l) => FPDFAnnot_GetFormFieldValue(form, a, b, l)),
                        new RectF(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)),
                        FPDFAnnot_IsChecked(form, a) != 0, opts, sel, (flags & 1) != 0, (flags & (1 << 12)) != 0));
                }
                finally { FPDFPage_CloseAnnot(a); }
            }
            return list;
        });
    }

    private delegate CULong Reader(char* buffer, CULong len);
    private static string Read(Reader r)
    {
        var len = r(null, new CULong(0)).Value;
        if (len <= 2) return "";
        var buf = new char[len / 2];
        fixed (char* p = buf) r(p, new CULong((nuint)len));
        return new string(buf, 0, (int)(len / 2) - 1);
    }

    public static void SetText(PdfDocument doc, int pageIndex, FormField f, string value)
    {
        var old = f.Value;
        Apply(doc, pageIndex, f.AnnotIndex, value);
        long key = doc.GetPage(pageIndex).Key;
        doc.Undo.Push(new DelegateEdit("Fill Form", d => Apply(d, d.IndexOf(key), f.AnnotIndex, old), d => Apply(d, d.IndexOf(key), f.AnnotIndex, value)));
    }

    private static void Apply(PdfDocument doc, int pageIndex, int annotIndex, string value)
    {
        doc.WithPage(pageIndex, page =>
        {
            var a = FPDFPage_GetAnnot(page, annotIndex);
            try
            {
                FORM_SetFocusedAnnot(doc.FormHandle, a);
                FORM_SelectAllText(doc.FormHandle, page);
                fixed (char* p = value + "\0") FORM_ReplaceSelection(doc.FormHandle, page, p);
                FORM_ForceToKillFocus(doc.FormHandle);
            }
            finally { FPDFPage_CloseAnnot(a); }
            doc.MarkContentChanged(pageIndex);
            doc.MarkDirty();
            return true;
        });
    }

    /// <summary>Toggles a check box / selects a radio button by clicking it in the form engine.</summary>
    public static void Click(PdfDocument doc, int pageIndex, FormField f)
    {
        void Do(PdfDocument d, int idx) => d.WithPage(idx, page =>
        {
            double x = (f.Rect.Left + f.Rect.Right) / 2, y = (f.Rect.Bottom + f.Rect.Top) / 2;
            FORM_OnLButtonDown(d.FormHandle, page, 0, x, y);
            FORM_OnLButtonUp(d.FormHandle, page, 0, x, y);
            FORM_ForceToKillFocus(d.FormHandle);
            d.MarkContentChanged(idx);
            d.MarkDirty();
            return true;
        });
        Do(doc, pageIndex);
        long key = doc.GetPage(pageIndex).Key;
        if (f.Type == FormFieldCheckBox) doc.Undo.Push(new DelegateEdit("Fill Form", d => Do(d, d.IndexOf(key)), d => Do(d, d.IndexOf(key))));
    }

    public static void Select(PdfDocument doc, int pageIndex, FormField f, int optionIndex)
    {
        doc.WithPage(pageIndex, page =>
        {
            var a = FPDFPage_GetAnnot(page, f.AnnotIndex);
            try
            {
                FORM_SetFocusedAnnot(doc.FormHandle, a);
                FORM_SetIndexSelected(doc.FormHandle, page, optionIndex, 1);
                FORM_ForceToKillFocus(doc.FormHandle);
            }
            finally { FPDFPage_CloseAnnot(a); }
            doc.MarkContentChanged(pageIndex);
            doc.MarkDirty();
            return true;
        });
    }
}
