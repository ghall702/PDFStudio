using System.Globalization;
using System.Text;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using static PdfStudio.Core.Pdfium.Native;
using PdfDoc = PdfSharp.Pdf.PdfDocument;

namespace PdfStudio.Core.Editing;

public enum NewFieldKind { Text, CheckBox, Radio, Dropdown }

/// <summary>A field to create. <see cref="Rect"/> is in PDF page space (points, origin bottom-left, unrotated page).</summary>
public sealed record NewFormField
{
    public NewFieldKind Kind { get; init; }
    public int PageIndex { get; init; }
    public RectF Rect { get; init; }
    public string Name { get; init; } = "";
    public string? Value { get; init; }
    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();
    /// <summary>Radio buttons with the same group name are mutually exclusive; <see cref="Value"/> is this button's option name.</summary>
    public string? Group { get; init; }
    public bool Multiline { get; init; }
    public bool Required { get; init; }
    public float FontSize { get; init; } = 11;
    /// <summary>Where a detected field came from (for the review list).</summary>
    public string? DetectedFrom { get; init; }
}

/// <summary>
/// Creates interactive AcroForm fields (text, check box, radio group, drop-down) with stored appearance streams, so they
/// display and print correctly everywhere and can be filled in PDF Studio, Acrobat, browsers and PDF Expert.
/// </summary>
public static class FormBuilder
{
    public static void AddFields(string inputPath, string outputPath, IReadOnlyList<NewFormField> fields, string? password = null)
    {
        var tmp = outputPath + ".tmp";
        try
        {
            using (var doc = password == null ? PdfReader.Open(inputPath, PdfDocumentOpenMode.Modify) : PdfReader.Open(inputPath, password, PdfDocumentOpenMode.Modify))
            {
                var form = EnsureAcroForm(doc);
                var fieldsArr = form.Elements.GetArray("/Fields")!;
                var used = new HashSet<string>(ExistingNames(fieldsArr), StringComparer.Ordinal);
                foreach (var group in fields.Where(f => f.Kind == NewFieldKind.Radio).GroupBy(f => f.Group ?? f.Name))
                    fieldsArr.Elements.Add(AddRadioGroup(doc, Unique(group.Key, used), group.ToList()).Reference!);
                foreach (var f in fields.Where(f => f.Kind != NewFieldKind.Radio))
                {
                    var name = Unique(string.IsNullOrWhiteSpace(f.Name) ? f.Kind.ToString() : f.Name, used);
                    var widget = f.Kind switch
                    {
                        NewFieldKind.CheckBox => CheckBox(doc, f, name),
                        NewFieldKind.Dropdown => Dropdown(doc, f, name),
                        _ => TextField(doc, f, name),
                    };
                    Attach(doc, f.PageIndex, widget);
                    fieldsArr.Elements.Add(widget.Reference!);
                }
                doc.Save(tmp);
            }
            File.Move(tmp, outputPath, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static IEnumerable<string> ExistingNames(PdfArray fields)
    {
        for (int i = 0; i < fields.Elements.Count; i++)
            if (fields.Elements.GetDictionary(i)?.Elements.GetString("/T") is { Length: > 0 } t) yield return t;
    }

    private static string Unique(string name, HashSet<string> used)
    {
        name = name.Replace('.', ' ').Trim();
        if (name.Length == 0) name = "Field";
        var n = name; int k = 2;
        while (!used.Add(n)) n = $"{name} {k++}";
        return n;
    }

    private static PdfDictionary EnsureAcroForm(PdfDoc doc)
    {
        var cat = doc.Internals.Catalog;
        var form = cat.Elements.GetDictionary("/AcroForm");
        if (form == null)
        {
            form = new PdfDictionary(doc);
            doc.Internals.AddObject(form);
            cat.Elements["/AcroForm"] = form.Reference;
        }
        if (form.Elements.GetArray("/Fields") == null) form.Elements["/Fields"] = new PdfArray(doc);
        var dr = form.Elements.GetDictionary("/DR") ?? new PdfDictionary(doc);
        var fonts = dr.Elements.GetDictionary("/Font") ?? new PdfDictionary(doc);
        if (!fonts.Elements.ContainsKey("/Helv")) fonts.Elements["/Helv"] = StandardFont(doc, "Helvetica", true).Reference;
        if (!fonts.Elements.ContainsKey("/ZaDb")) fonts.Elements["/ZaDb"] = StandardFont(doc, "ZapfDingbats", false).Reference;
        dr.Elements["/Font"] = fonts;
        form.Elements["/DR"] = dr;
        if (!form.Elements.ContainsKey("/DA")) form.Elements.SetString("/DA", "/Helv 0 Tf 0 g");
        form.Elements.Remove("/NeedAppearances"); // appearances are stored
        return form;
    }

    private static PdfDictionary StandardFont(PdfDoc doc, string name, bool winAnsi)
    {
        var f = new PdfDictionary(doc);
        f.Elements.SetName("/Type", "/Font");
        f.Elements.SetName("/Subtype", "/Type1");
        f.Elements.SetName("/BaseFont", "/" + name);
        if (winAnsi) f.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        doc.Internals.AddObject(f);
        return f;
    }

    private static PdfDictionary FontResources(PdfDoc doc)
        => doc.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetDictionary("/DR")!;

    private static PdfDictionary Widget(PdfDoc doc, NewFormField f)
    {
        var w = new PdfDictionary(doc);
        w.Elements.SetName("/Type", "/Annot");
        w.Elements.SetName("/Subtype", "/Widget");
        w.Elements["/Rect"] = new PdfArray(doc, N(f.Rect.Left), N(f.Rect.Bottom), N(f.Rect.Right), N(f.Rect.Top));
        w.Elements.SetInteger("/F", 4);
        var mk = new PdfDictionary(doc);
        mk.Elements["/BC"] = new PdfArray(doc, N(0.55f), N(0.55f), N(0.6f));
        mk.Elements["/BG"] = new PdfArray(doc, N(1), N(1), N(1));
        w.Elements["/MK"] = mk;
        if (f.PageIndex >= 0 && f.PageIndex < doc.PageCount) w.Elements["/P"] = doc.Pages[f.PageIndex].Reference;
        doc.Internals.AddObject(w);
        return w;
    }

    private static PdfReal N(float v) => new(Math.Round(v, 3));

    private static void Attach(PdfDoc doc, int pageIndex, PdfDictionary widget)
    {
        var page = doc.Pages[Math.Clamp(pageIndex, 0, doc.PageCount - 1)];
        var annots = page.Elements.GetArray("/Annots");
        if (annots == null) { annots = new PdfArray(doc); page.Elements["/Annots"] = annots; }
        annots.Elements.Add(widget.Reference!);
    }

    private static PdfDictionary Appearance(PdfDoc doc, float w, float h, string content)
    {
        var x = new PdfDictionary(doc);
        x.Elements.SetName("/Type", "/XObject");
        x.Elements.SetName("/Subtype", "/Form");
        x.Elements["/BBox"] = new PdfArray(doc, N(0), N(0), N(w), N(h));
        x.Elements["/Resources"] = FontResources(doc);
        x.CreateStream(Encoding.Latin1.GetBytes(content));
        doc.Internals.AddObject(x);
        return x;
    }

    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Box(float w, float h) => $"1 1 1 rg 0 0 {F(w)} {F(h)} re f 0.55 0.55 0.6 RG 1 w 0.5 0.5 {F(w - 1)} {F(h - 1)} re S\n";

    private static string Lit(string s)
    {
        var sb = new StringBuilder("(");
        foreach (var c in s)
        {
            if (c is '(' or ')' or '\\') sb.Append('\\').Append(c);
            else if (c < 256) sb.Append(c);
            else sb.Append('?');
        }
        return sb.Append(')').ToString();
    }

    private static PdfDictionary TextField(PdfDoc doc, NewFormField f, string name)
    {
        var w = Widget(doc, f);
        w.Elements.SetName("/FT", "/Tx");
        w.Elements.SetString("/T", name);
        float size = f.Multiline ? f.FontSize : Math.Min(f.FontSize, Math.Max(6, f.Rect.Height * 0.62f));
        w.Elements.SetString("/DA", $"/Helv {F(size)} Tf 0 g");
        int ff = (f.Multiline ? 4096 : 0) | (f.Required ? 2 : 0);
        if (ff != 0) w.Elements.SetInteger("/Ff", ff);
        if (!string.IsNullOrEmpty(f.Value)) w.Elements.SetString("/V", f.Value);
        float width = f.Rect.Width, height = f.Rect.Height;
        float y = f.Multiline ? height - size - 2 : (height - size * 0.72f) / 2;
        var ap = Box(width, height) + "/Tx BMC\nq 1 1 " + F(width - 2) + " " + F(height - 2) + " re W n\n" +
                 (string.IsNullOrEmpty(f.Value) ? "" : $"BT /Helv {F(size)} Tf 0 g 3 {F(y)} Td {Lit(f.Value!)} Tj ET\n") + "Q EMC\n";
        var apDict = new PdfDictionary(doc);
        apDict.Elements["/N"] = Appearance(doc, width, height, ap).Reference;
        w.Elements["/AP"] = apDict;
        return w;
    }

    private static PdfDictionary CheckBox(PdfDoc doc, NewFormField f, string name)
    {
        var w = Widget(doc, f);
        w.Elements.SetName("/FT", "/Btn");
        w.Elements.SetString("/T", name);
        bool on = f.Value is "Yes" or "true" or "on";
        w.Elements.SetName("/V", on ? "/Yes" : "/Off");
        w.Elements.SetName("/AS", on ? "/Yes" : "/Off");
        float width = f.Rect.Width, height = f.Rect.Height, size = Math.Min(width, height) * 0.8f;
        w.Elements.SetString("/DA", $"/ZaDb {F(size)} Tf 0 g");
        w.Elements.GetDictionary("/MK")!.Elements.SetString("/CA", "4");
        var yes = Box(width, height) + $"q BT /ZaDb {F(size)} Tf 0 g {F((width - size * 0.75f) / 2)} {F((height - size * 0.7f) / 2)} Td (4) Tj ET Q\n";
        var n = new PdfDictionary(doc);
        n.Elements["/Yes"] = Appearance(doc, width, height, yes).Reference;
        n.Elements["/Off"] = Appearance(doc, width, height, Box(width, height)).Reference;
        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = n;
        w.Elements["/AP"] = ap;
        return w;
    }

    private static PdfDictionary AddRadioGroup(PdfDoc doc, string name, List<NewFormField> buttons)
    {
        var parent = new PdfDictionary(doc);
        parent.Elements.SetName("/FT", "/Btn");
        parent.Elements.SetString("/T", name);
        parent.Elements.SetInteger("/Ff", 32768 | 16384);
        doc.Internals.AddObject(parent);
        var kids = new PdfArray(doc);
        string? selected = null;
        for (int i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            var option = PdfNameSafe(string.IsNullOrWhiteSpace(b.Value) ? $"Choice{i + 1}" : b.Value!);
            var w = Widget(doc, b);
            w.Elements["/Parent"] = parent.Reference;
            float width = b.Rect.Width, height = b.Rect.Height, d = Math.Min(width, height), size = d * 0.6f;
            w.Elements.GetDictionary("/MK")!.Elements.SetString("/CA", "l");
            w.Elements.SetString("/DA", $"/ZaDb {F(size)} Tf 0 g");
            string circle = $"1 1 1 rg 0.55 0.55 0.6 RG 1 w {Circle(width / 2, height / 2, d / 2 - 1)} b\n";
            string dot = $"0 g {Circle(width / 2, height / 2, d / 4)} f\n";
            var n = new PdfDictionary(doc);
            n.Elements["/" + option] = Appearance(doc, width, height, circle + dot).Reference;
            n.Elements["/Off"] = Appearance(doc, width, height, circle).Reference;
            var ap = new PdfDictionary(doc);
            ap.Elements["/N"] = n;
            w.Elements["/AP"] = ap;
            bool on = b.Options.Contains("selected");
            if (on) selected = option;
            w.Elements.SetName("/AS", on ? "/" + option : "/Off");
            Attach(doc, b.PageIndex, w);
            kids.Elements.Add(w.Reference!);
        }
        parent.Elements["/Kids"] = kids;
        parent.Elements.SetName("/V", selected != null ? "/" + selected : "/Off");
        return parent;
    }

    private static string PdfNameSafe(string s) => new string(s.Where(c => c > 32 && c < 127 && "()<>[]{}/%#".IndexOf(c) < 0).ToArray()) is { Length: > 0 } n ? n : "Choice";

    private static string Circle(float cx, float cy, float r)
    {
        const float k = 0.5523f;
        float o = r * k;
        return $"{F(cx + r)} {F(cy)} m {F(cx + r)} {F(cy + o)} {F(cx + o)} {F(cy + r)} {F(cx)} {F(cy + r)} c " +
               $"{F(cx - o)} {F(cy + r)} {F(cx - r)} {F(cy + o)} {F(cx - r)} {F(cy)} c " +
               $"{F(cx - r)} {F(cy - o)} {F(cx - o)} {F(cy - r)} {F(cx)} {F(cy - r)} c " +
               $"{F(cx + o)} {F(cy - r)} {F(cx + r)} {F(cy - o)} {F(cx + r)} {F(cy)} c";
    }

    private static PdfDictionary Dropdown(PdfDoc doc, NewFormField f, string name)
    {
        var w = Widget(doc, f);
        w.Elements.SetName("/FT", "/Ch");
        w.Elements.SetString("/T", name);
        w.Elements.SetInteger("/Ff", 131072 | (f.Required ? 2 : 0));
        var opts = new PdfArray(doc);
        foreach (var o in f.Options) opts.Elements.Add(new PdfString(o));
        w.Elements["/Opt"] = opts;
        var value = f.Value ?? f.Options.FirstOrDefault() ?? "";
        if (value.Length > 0) w.Elements.SetString("/V", value);
        float size = Math.Min(f.FontSize, Math.Max(6, f.Rect.Height * 0.62f)), width = f.Rect.Width, height = f.Rect.Height;
        w.Elements.SetString("/DA", $"/Helv {F(size)} Tf 0 g");
        var ap = Box(width, height) + "/Tx BMC\nq 1 1 " + F(width - 2) + " " + F(height - 2) + " re W n\n" +
                 (value.Length == 0 ? "" : $"BT /Helv {F(size)} Tf 0 g 3 {F((height - size * 0.72f) / 2)} Td {Lit(value)} Tj ET\n") + "Q EMC\n";
        var apDict = new PdfDictionary(doc);
        apDict.Elements["/N"] = Appearance(doc, width, height, ap).Reference;
        w.Elements["/AP"] = apDict;
        return w;
    }
}

/// <summary>
/// Suggests fields on flat (non-interactive) forms: underscore runs (“Name: ________”) and empty boxes become text fields,
/// small empty squares become check boxes. Labels come from the text to the left. Suggestions are reviewed before creating.
/// </summary>
public static unsafe class FormFieldDetector
{
    public static List<NewFormField> Detect(Documents.PdfDocument doc, int pageIndex)
    {
        var result = new List<NewFormField>();
        var existing = FormFiller.GetFields(doc, pageIndex).Select(f => f.Rect).ToList();
        var chars = doc.GetChars(pageIndex, GatePriority.Background);
        // 1. Underscore runs.
        for (int i = 0; i < chars.Count; i++)
        {
            if (chars[i].Ch != '_') continue;
            int j = i;
            while (j + 1 < chars.Count && chars[j + 1].Ch == '_' && Math.Abs(chars[j + 1].Box.Bottom - chars[i].Box.Bottom) < 2) j++;
            if (j - i + 1 >= 4)
            {
                var a = chars[i].Box; var b = chars[j].Box;
                float h = Math.Max(12, chars[i].FontSize * 1.3f);
                var rect = new RectF(a.Left, a.Bottom - 1, b.Right, a.Bottom - 1 + h);
                result.Add(new NewFormField { Kind = NewFieldKind.Text, PageIndex = pageIndex, Rect = rect, Name = LabelLeftOf(chars, i) ?? $"Field {result.Count + 1}", DetectedFrom = "underline" });
            }
            i = j;
        }
        // 2. Empty boxes drawn as paths.
        var info = doc.GetPage(pageIndex);
        var boxes = doc.WithPage(pageIndex, page =>
        {
            var list = new List<RectF>();
            int n = FPDFPage_CountObjects(page);
            for (int k = 0; k < n; k++)
            {
                var obj = FPDFPage_GetObject(page, k);
                if (FPDFPageObj_GetType(obj) != PageObjPath) continue;
                float l, bt, r, t;
                if (FPDFPageObj_GetBounds(obj, &l, &bt, &r, &t) == 0) continue;
                int fill, stroke;
                if (FPDFPath_GetDrawMode(obj, &fill, &stroke) == 0 || stroke == 0) continue;
                int segs = FPDFPath_CountSegments(obj);
                if (segs is < 4 or > 6) continue; // rectangles only
                list.Add(new RectF(l, bt, r, t));
            }
            return list;
        }, GatePriority.Background);
        foreach (var r in boxes)
        {
            float w = r.Right - r.Left, h = r.Top - r.Bottom;
            if (w > info.Width * 0.9f || h > info.Height * 0.5f) continue;
            if (ContainsText(chars, r)) continue;
            NewFieldKind? kind = w is >= 6 and <= 24 && Math.Abs(w - h) < 2.5f ? NewFieldKind.CheckBox
                : w >= 40 && h is >= 10 and <= 200 && h < w ? NewFieldKind.Text : null;
            if (kind == null) continue;
            var label = LabelNear(chars, r) ?? (kind == NewFieldKind.CheckBox ? $"Check box {result.Count + 1}" : $"Field {result.Count + 1}");
            result.Add(new NewFormField { Kind = kind.Value, PageIndex = pageIndex, Rect = r, Name = label, Multiline = kind == NewFieldKind.Text && h > 36, DetectedFrom = "box" });
        }
        // Drop suggestions that overlap existing fields or each other.
        var final = new List<NewFormField>();
        foreach (var f in result)
        {
            if (existing.Any(e => Overlap(e, f.Rect) > 0.3f) || final.Any(x => Overlap(x.Rect, f.Rect) > 0.3f)) continue;
            final.Add(f);
        }
        return final;
    }

    private static float Overlap(RectF a, RectF b)
    {
        float w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left), h = Math.Min(a.Top, b.Top) - Math.Max(a.Bottom, b.Bottom);
        if (w <= 0 || h <= 0) return 0;
        float area = Math.Min((a.Right - a.Left) * (a.Top - a.Bottom), (b.Right - b.Left) * (b.Top - b.Bottom));
        return area <= 0 ? 0 : w * h / area;
    }

    private static bool ContainsText(IReadOnlyList<PdfChar> chars, RectF r)
        => chars.Any(c => !char.IsWhiteSpace(c.Ch) && c.Ch != '_' && c.Box.Left >= r.Left + 1 && c.Box.Right <= r.Right - 1 && c.Box.Bottom >= r.Bottom + 1 && c.Box.Top <= r.Top - 1);

    private static string? LabelLeftOf(IReadOnlyList<PdfChar> chars, int index)
    {
        var sb = new StringBuilder();
        float y = chars[index].Box.Bottom;
        for (int k = index - 1; k >= 0 && sb.Length < 60; k--)
        {
            var c = chars[k];
            if (Math.Abs(c.Box.Bottom - y) > 3 && c.Ch is not (' ' or '\r' or '\n')) break;
            if (c.Ch is '\r' or '\n') break;
            sb.Insert(0, c.Ch);
        }
        return Clean(sb.ToString());
    }

    private static string? LabelNear(IReadOnlyList<PdfChar> chars, RectF r)
    {
        float midY = (r.Bottom + r.Top) / 2;
        // Text on the same line to the left, else just above, else just to the right (check-box captions).
        var left = chars.Where(c => c.Box.Right <= r.Left + 1 && c.Box.Right >= r.Left - 220 && Math.Abs((c.Box.Bottom + c.Box.Top) / 2 - midY) < Math.Max(6, (r.Top - r.Bottom) / 2)).ToList();
        var right = chars.Where(c => c.Box.Left >= r.Right - 1 && c.Box.Left <= r.Right + 220 && Math.Abs((c.Box.Bottom + c.Box.Top) / 2 - midY) < 6).ToList();
        var above = chars.Where(c => c.Box.Bottom >= r.Top - 1 && c.Box.Bottom <= r.Top + 16 && c.Box.Left >= r.Left - 2 && c.Box.Right <= r.Right + 2).ToList();
        foreach (var set in r.Right - r.Left < 25 ? new[] { right, left, above } : new[] { left, above, right })
        {
            var s = Clean(new string(set.OrderBy(c => c.Box.Left).Select(c => c.Ch).ToArray()));
            if (s != null) return s;
        }
        return null;
    }

    private static string? Clean(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s.Replace('_', ' '), @"\s+", " ").Trim().TrimEnd(':', '.', ' ').Trim();
        return s.Count(char.IsLetter) >= 2 ? (s.Length > 40 ? s[..40].Trim() : s) : null;
    }
}
