using System.Globalization;
using System.Security;
using System.Text;
using DocumentFormat.OpenXml.Packaging;

namespace PdfStudio.Core.Presentation;

/// <summary>Theme colours/fonts written into the .pptx theme so PowerPoint's own pickers offer the deck's palette.</summary>
public sealed record PptxTheme(string Name, Rgb Dark1, Rgb Light1, Rgb Dark2, Rgb Light2, Rgb[] Accents, string HeadingFont, string BodyFont)
{
    public static PptxTheme Default => new("PDF Studio", Rgb.Black, Rgb.White, Rgb.Parse("1F2937"), Rgb.Parse("F3F4F6"),
        new[] { "2563EB", "16A34A", "F59E0B", "DC2626", "7C3AED", "0891B2" }.Select(Rgb.Parse).ToArray(), "Calibri Light", "Calibri");
}

/// <summary>
/// Writes slide scenes as a native PresentationML package: every text is an editable text box, shapes are
/// PowerPoint preset shapes, tables are PowerPoint tables, charts are native charts with an embedded workbook
/// ("Edit Data" works), images are pictures with non-destructive crops, notes are real speaker notes.
/// </summary>
public static class PptxWriter
{
    private const long Emu = 12700; // per point
    internal const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    internal const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    internal const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    internal const string NsC = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static string Ns => $"xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\" xmlns:p=\"{NsP}\"";

    public static void Write(IReadOnlyList<SlideScene> slides, string path, PptxTheme? theme = null, string title = "")
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        Write(slides, fs, theme, title);
    }

    public static void Write(IReadOnlyList<SlideScene> slides, Stream stream, PptxTheme? theme = null, string title = "")
    {
        theme ??= PptxTheme.Default;
        double w = slides.Count > 0 ? slides[0].Width : 960, h = slides.Count > 0 ? slides[0].Height : 540;
        using var pkg = PresentationDocument.Create(stream, DocumentFormat.OpenXml.PresentationDocumentType.Presentation);
        pkg.PackageProperties.Title = title;
        pkg.PackageProperties.Creator = "PDF Studio";
        var pres = pkg.AddPresentationPart();
        var master = pres.AddNewPart<SlideMasterPart>("rIdMaster");
        var layout = master.AddNewPart<SlideLayoutPart>("rId1");
        layout.AddPart(master, "rId1");
        var themePart = master.AddNewPart<ThemePart>("rIdTheme");
        pres.AddPart(themePart, "rIdTheme");
        Feed(themePart, ThemeXml(theme));
        Feed(master, MasterXml(theme));
        Feed(layout, $"<p:sldLayout {Ns} type=\"blank\" preserve=\"1\"><p:cSld name=\"Blank\"><p:spTree>{GroupHeader()}</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>");
        var notesMaster = pres.AddNewPart<NotesMasterPart>("rIdNotesMaster");
        var notesTheme = notesMaster.AddNewPart<ThemePart>("rId1");
        Feed(notesTheme, ThemeXml(theme with { Name = "Notes" }));
        Feed(notesMaster, NotesMasterXml());

        var sldIds = new StringBuilder();
        uint sid = 256;
        int n = 0;
        foreach (var scene in slides)
        {
            n++;
            var slidePart = pres.AddNewPart<SlidePart>("rIdSlide" + n);
            slidePart.AddPart(layout, "rIdLayout");
            Feed(slidePart, SlideXml(scene, slidePart));
            if (!string.IsNullOrWhiteSpace(scene.Notes))
            {
                var notes = slidePart.AddNewPart<NotesSlidePart>("rIdNotes");
                notes.AddPart(notesMaster, "rId1");
                notes.AddPart(slidePart, "rId2");
                Feed(notes, NotesXml(scene.Notes!));
            }
            sldIds.Append($"<p:sldId id=\"{sid++}\" r:id=\"rIdSlide{n}\"/>");
        }
        Feed(pres, $"<p:presentation {Ns} saveSubsetFonts=\"1\"><p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rIdMaster\"/></p:sldMasterIdLst>" +
                   $"<p:notesMasterIdLst><p:notesMasterId r:id=\"rIdNotesMaster\"/></p:notesMasterIdLst>" +
                   (slides.Count > 0 ? $"<p:sldIdLst>{sldIds}</p:sldIdLst>" : "") +
                   $"<p:sldSz cx=\"{E(w)}\" cy=\"{E(h)}\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/>" +
                   $"<p:defaultTextStyle><a:defPPr><a:defRPr lang=\"en-GB\"/></a:defPPr></p:defaultTextStyle></p:presentation>");
    }

    internal static void Feed(OpenXmlPart part, string xml)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml));
        part.FeedData(ms);
    }

    internal static string E(double pt) => ((long)Math.Round(pt * Emu)).ToString(CultureInfo.InvariantCulture);
    internal static string X(string s) => SecurityElement.Escape(new string(s.Where(c => c == '\t' || c == '\n' || c >= 0x20).ToArray())) ?? "";
    private static string Pct(double f) => ((int)Math.Round(f * 100000)).ToString(CultureInfo.InvariantCulture);

    internal static string GroupHeader() => "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>";

    // ------------------------------------------------------------------ slide

    internal static string SlideXml(SlideScene s, SlidePart part, string? layoutPlaceholderXml = null)
    {
        var sb = new StringBuilder();
        sb.Append($"<p:sld {Ns}><p:cSld");
        if (!string.IsNullOrEmpty(s.LayoutName)) sb.Append($" name=\"{X(s.LayoutName)}\"");
        sb.Append("><p:bg><p:bgPr>");
        if (s.BackgroundImage != null)
        {
            var rid = AddImage(part, s.BackgroundImage, "image/jpeg");
            sb.Append($"<a:blipFill dpi=\"0\" rotWithShape=\"1\"><a:blip r:embed=\"{rid}\"/><a:srcRect/><a:stretch><a:fillRect/></a:stretch></a:blipFill>");
        }
        else sb.Append(FillXml(s.Background));
        sb.Append("<a:effectLst/></p:bgPr></p:bg><p:spTree>").Append(GroupHeader());
        if (layoutPlaceholderXml != null) sb.Append(layoutPlaceholderXml);
        int id = 2;
        foreach (var e in s.Elements)
        {
            switch (e)
            {
                case ShapeElement sh: sb.Append(ShapeXml(sh, id++)); break;
                case ImageElement im when im.Data.Length > 0: sb.Append(PictureXml(im, id++, part)); break;
                case TableElement t: sb.Append(TableXml(t, id++)); break;
                case ChartElement c: sb.Append(ChartFrameXml(c, id++, part)); break;
            }
        }
        sb.Append("</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>");
        return sb.ToString();
    }

    private static string Xfrm(SceneElement e, string tag = "a:xfrm")
    {
        var rot = Math.Abs(e.Rotation) > 0.01 ? $" rot=\"{(int)(e.Rotation * 60000)}\"" : "";
        return $"<{tag}{rot}><a:off x=\"{E(e.X)}\" y=\"{E(e.Y)}\"/><a:ext cx=\"{E(Math.Max(e.W, 0.1))}\" cy=\"{E(Math.Max(e.H, 0.1))}\"/></{tag}>";
    }

    internal static string Color(Rgb c, double opacity = 1)
        => opacity < 0.999 ? $"<a:srgbClr val=\"{c.Hex}\"><a:alpha val=\"{Pct(opacity)}\"/></a:srgbClr>" : $"<a:srgbClr val=\"{c.Hex}\"/>";

    internal static string FillXml(Fill? f)
    {
        if (f == null) return "<a:noFill/>";
        if (f.GradientTo is { } to)
            return $"<a:gradFill rotWithShape=\"1\"><a:gsLst><a:gs pos=\"0\">{Color(f.Color, f.Opacity)}</a:gs><a:gs pos=\"100000\">{Color(to, f.GradientToOpacity ?? f.Opacity)}</a:gs></a:gsLst><a:lin ang=\"{(int)(f.GradientAngle * 60000)}\" scaled=\"0\"/></a:gradFill>";
        return $"<a:solidFill>{Color(f.Color, f.Opacity)}</a:solidFill>";
    }

    private static string Geometry(ShapeKind k, double corner) => k switch
    {
        ShapeKind.RoundRect => $"<a:prstGeom prst=\"roundRect\"><a:avLst><a:gd name=\"adj\" fmla=\"val {(int)(Math.Clamp(corner, 0, 0.5) * 100000)}\"/></a:avLst></a:prstGeom>",
        ShapeKind.Ellipse => "<a:prstGeom prst=\"ellipse\"><a:avLst/></a:prstGeom>",
        ShapeKind.Line => "<a:prstGeom prst=\"line\"><a:avLst/></a:prstGeom>",
        ShapeKind.Chevron => "<a:prstGeom prst=\"chevron\"><a:avLst/></a:prstGeom>",
        ShapeKind.RightArrow => "<a:prstGeom prst=\"rightArrow\"><a:avLst/></a:prstGeom>",
        ShapeKind.Triangle => "<a:prstGeom prst=\"triangle\"><a:avLst/></a:prstGeom>",
        ShapeKind.Diamond => "<a:prstGeom prst=\"diamond\"><a:avLst/></a:prstGeom>",
        ShapeKind.Hexagon => "<a:prstGeom prst=\"hexagon\"><a:avLst/></a:prstGeom>",
        ShapeKind.Pentagon => "<a:prstGeom prst=\"homePlate\"><a:avLst/></a:prstGeom>",
        _ => "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>",
    };

    private static string ShapeXml(ShapeElement s, int id)
    {
        var sb = new StringBuilder();
        bool textOnly = s.Fill == null && s.Stroke == null && s.Text != null && s.Kind == ShapeKind.Rect;
        sb.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{X(string.IsNullOrEmpty(s.Name) ? (textOnly ? "TextBox " : "Shape ") + id : s.Name)}\"/><p:cNvSpPr{(textOnly ? " txBox=\"1\"" : "")}/><p:nvPr/></p:nvSpPr>");
        sb.Append("<p:spPr>").Append(Xfrm(s)).Append(Geometry(s.Kind, s.Corner)).Append(FillXml(s.Fill));
        sb.Append(s.Stroke is { } st && s.StrokeWidth > 0 ? $"<a:ln w=\"{E(s.StrokeWidth)}\"><a:solidFill>{Color(st)}</a:solidFill></a:ln>" : "<a:ln><a:noFill/></a:ln>");
        if (s.Shadow) sb.Append("<a:effectLst><a:outerShdw blurRad=\"254000\" dist=\"50800\" dir=\"5400000\" algn=\"t\" rotWithShape=\"0\"><a:srgbClr val=\"000000\"><a:alpha val=\"16000\"/></a:srgbClr></a:outerShdw></a:effectLst>");
        sb.Append("</p:spPr>");
        sb.Append(TextBodyXml(s.Text, "p:txBody"));
        sb.Append("</p:sp>");
        return sb.ToString();
    }

    internal static string TextBodyXml(TextBody? t, string tag)
    {
        if (t == null) return $"<{tag}><a:bodyPr rtlCol=\"0\" anchor=\"ctr\"/><a:lstStyle/><a:p><a:endParaRPr lang=\"en-GB\" dirty=\"0\"/></a:p></{tag}>";
        var sb = new StringBuilder();
        string anchor = t.Anchor switch { TextAnchor.Middle => "ctr", TextAnchor.Bottom => "b", _ => "t" };
        var ins = E(t.InsetPt);
        sb.Append($"<{tag}><a:bodyPr wrap=\"square\" lIns=\"{ins}\" tIns=\"{ins}\" rIns=\"{ins}\" bIns=\"{ins}\" anchor=\"{anchor}\" rtlCol=\"0\"><a:noAutofit/></a:bodyPr><a:lstStyle/>");
        if (t.Paragraphs.Count == 0) sb.Append("<a:p><a:endParaRPr lang=\"en-GB\" dirty=\"0\"/></a:p>");
        foreach (var p in t.Paragraphs) sb.Append(ParagraphXml(p, t));
        sb.Append($"</{tag}>");
        return sb.ToString();
    }

    private static string ParagraphXml(TextParagraph p, TextBody t)
    {
        var sb = new StringBuilder("<a:p>");
        string algn = p.Align switch { TextAlignment.Center => "ctr", TextAlignment.Right => "r", TextAlignment.Justify => "just", _ => "l" };
        double indent = p.Bullet != null ? t.Size * 0.9 : 0;
        double marL = p.Level * t.Size * 1.4 + indent;
        sb.Append($"<a:pPr marL=\"{E(marL)}\" indent=\"{(p.Bullet != null ? "-" + E(indent) : "0")}\" algn=\"{algn}\">");
        sb.Append($"<a:lnSpc><a:spcPct val=\"{Pct(p.LineSpacing)}\"/></a:lnSpc>");
        sb.Append($"<a:spcBef><a:spcPts val=\"{(int)(p.SpaceBeforePt * 100)}\"/></a:spcBef><a:spcAft><a:spcPts val=\"{(int)(p.SpaceAfterPt * 100)}\"/></a:spcAft>");
        if (p.Bullet != null)
        {
            if (p.BulletColor is { } bc) sb.Append($"<a:buClr>{Color(bc)}</a:buClr>");
            sb.Append($"<a:buFont typeface=\"Arial\"/><a:buChar char=\"{X(p.Bullet)}\"/>");
        }
        else sb.Append("<a:buNone/>");
        sb.Append("</a:pPr>");
        foreach (var r in p.Runs) sb.Append(RunXml(r, t));
        sb.Append($"<a:endParaRPr lang=\"en-GB\" sz=\"{(int)(t.Size * 100)}\" dirty=\"0\"/></a:p>");
        return sb.ToString();
    }

    private static string RunXml(Run r, TextBody t)
    {
        double size = r.Size ?? t.Size;
        bool b = r.Bold || t.Bold, i = r.Italic || t.Italic;
        var font = r.Font ?? t.Font;
        var spc = Math.Abs(t.LetterSpacing) > 0.01 ? $" spc=\"{(int)(t.LetterSpacing * 100)}\"" : "";
        var cap = t.AllCaps ? " cap=\"all\"" : "";
        return $"<a:r><a:rPr lang=\"en-GB\" sz=\"{(int)Math.Round(size * 100)}\" b=\"{(b ? 1 : 0)}\" i=\"{(i ? 1 : 0)}\"{spc}{cap} dirty=\"0\">" +
               $"<a:solidFill>{Color(r.Color ?? t.Color)}</a:solidFill><a:latin typeface=\"{X(font)}\"/><a:cs typeface=\"{X(font)}\"/></a:rPr><a:t>{X(r.Text)}</a:t></a:r>";
    }

    private static string AddImage(SlidePart part, byte[] data, string contentType)
    {
        bool jpeg = data.Length > 2 && data[0] == 0xFF && data[1] == 0xD8;
        var ip = part.AddImagePart(jpeg ? ImagePartType.Jpeg : ImagePartType.Png);
        using (var ms = new MemoryStream(data)) ip.FeedData(ms);
        return part.GetIdOfPart(ip);
    }

    private static string PictureXml(ImageElement im, int id, SlidePart part)
    {
        var rid = AddImage(part, im.Data, im.ContentType);
        var (l, t, r, b) = im.Crop;
        string geom = im.Shape switch
        {
            ImageShape.Ellipse => "<a:prstGeom prst=\"ellipse\"><a:avLst/></a:prstGeom>",
            ImageShape.RoundRect => "<a:prstGeom prst=\"roundRect\"><a:avLst><a:gd name=\"adj\" fmla=\"val 8000\"/></a:avLst></a:prstGeom>",
            _ => "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>",
        };
        var ln = im.Border is { } bc ? $"<a:ln w=\"{E(3)}\"><a:solidFill>{Color(bc)}</a:solidFill></a:ln>" : "";
        return $"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"{X(string.IsNullOrEmpty(im.Name) ? "Picture " + id : im.Name)}\" descr=\"{X(im.AltText ?? "")}\"/><p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>" +
               $"<p:blipFill><a:blip r:embed=\"{rid}\"/><a:srcRect l=\"{Pct(l)}\" t=\"{Pct(t)}\" r=\"{Pct(r)}\" b=\"{Pct(b)}\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>" +
               $"<p:spPr>{Xfrm(im)}{geom}{ln}</p:spPr></p:pic>";
    }

    private static string CellBorder(string tag, Rgb c) => $"<a:{tag} w=\"{E(0.75)}\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\"><a:solidFill>{Color(c)}</a:solidFill><a:prstDash val=\"solid\"/></a:{tag}>";

    private static string TableXml(TableElement t, int id)
    {
        int cols = t.Rows.Count == 0 ? 1 : t.Rows.Max(r => r.Count);
        int rows = Math.Max(1, t.Rows.Count);
        double colW = t.W / cols, rowH = t.H / rows;
        var sb = new StringBuilder();
        sb.Append($"<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id=\"{id}\" name=\"{X(string.IsNullOrEmpty(t.Name) ? "Table " + id : t.Name)}\"/><p:cNvGraphicFramePr><a:graphicFrameLocks noGrp=\"1\"/></p:cNvGraphicFramePr><p:nvPr/></p:nvGraphicFramePr>");
        sb.Append(Xfrm(t, "p:xfrm"));
        sb.Append("<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/table\"><a:tbl><a:tblPr firstRow=\"1\" bandRow=\"1\"/><a:tblGrid>");
        for (int c = 0; c < cols; c++) sb.Append($"<a:gridCol w=\"{E(colW)}\"/>");
        sb.Append("</a:tblGrid>");
        for (int r = 0; r < t.Rows.Count; r++)
        {
            sb.Append($"<a:tr h=\"{E(rowH)}\">");
            bool header = r == 0;
            var fill = header ? t.HeaderFill : r % 2 == 0 ? t.BandFill : t.BodyFill;
            var color = header ? t.HeaderText : t.BodyText;
            for (int c = 0; c < cols; c++)
            {
                var text = c < t.Rows[r].Count ? t.Rows[r][c] : "";
                sb.Append($"<a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:pPr algn=\"l\"/><a:r><a:rPr lang=\"en-GB\" sz=\"{(int)(t.Size * 100)}\" b=\"{(header ? 1 : 0)}\" dirty=\"0\"><a:solidFill>{Color(color)}</a:solidFill><a:latin typeface=\"{X(t.Font)}\"/></a:rPr><a:t>{X(text)}</a:t></a:r></a:p></a:txBody>");
                sb.Append($"<a:tcPr marL=\"{E(6)}\" marR=\"{E(6)}\" marT=\"{E(4)}\" marB=\"{E(4)}\" anchor=\"ctr\">{CellBorder("lnL", t.Border)}{CellBorder("lnR", t.Border)}{CellBorder("lnT", t.Border)}{CellBorder("lnB", t.Border)}<a:solidFill>{Color(fill)}</a:solidFill></a:tcPr></a:tc>");
            }
            sb.Append("</a:tr>");
        }
        sb.Append("</a:tbl></a:graphicData></a:graphic></p:graphicFrame>");
        return sb.ToString();
    }

    private static string ChartFrameXml(ChartElement c, int id, SlidePart part)
    {
        var chartPart = part.AddNewPart<ChartPart>();
        var rid = part.GetIdOfPart(chartPart);
        var wb = chartPart.AddEmbeddedPackagePart("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        using (var ms = new MemoryStream())
        {
            var rows = new List<List<string>> { new[] { "" }.Concat(c.Series.Select(s => s.Name)).ToList() };
            for (int i = 0; i < c.Categories.Count; i++)
                rows.Add(new[] { c.Categories[i] }.Concat(c.Series.Select(s => i < s.Values.Count ? s.Values[i].ToString(CultureInfo.InvariantCulture) : "")).ToList());
            Conversion.PdfConverter.WriteXlsx(ms, new[] { ("Sheet1", rows) });
            ms.Position = 0;
            wb.FeedData(ms);
        }
        Feed(chartPart, ChartXml(c, chartPart.GetIdOfPart(wb)));
        return $"<p:graphicFrame><p:nvGraphicFramePr><p:cNvPr id=\"{id}\" name=\"{X(string.IsNullOrEmpty(c.Name) ? "Chart " + id : c.Name)}\"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr>{Xfrm(c, "p:xfrm")}" +
               $"<a:graphic><a:graphicData uri=\"{NsC}\"><c:chart xmlns:c=\"{NsC}\" r:id=\"{rid}\"/></a:graphicData></a:graphic></p:graphicFrame>";
    }

    private static string Col(int i) => ((char)('B' + i)).ToString();

    private static string TxPr(ChartElement c, double size) =>
        $"<c:txPr><a:bodyPr/><a:lstStyle/><a:p><a:pPr><a:defRPr sz=\"{(int)(size * 100)}\"><a:solidFill>{Color(c.TextColor)}</a:solidFill><a:latin typeface=\"{X(c.Font)}\"/></a:defRPr></a:pPr><a:endParaRPr lang=\"en-GB\"/></a:p></c:txPr>";

    private static string ChartXml(ChartElement c, string wbRid)
    {
        var sb = new StringBuilder();
        sb.Append($"<c:chartSpace xmlns:c=\"{NsC}\" xmlns:a=\"{NsA}\" xmlns:r=\"{NsR}\"><c:roundedCorners val=\"0\"/><c:chart>");
        if (!string.IsNullOrEmpty(c.Title))
            sb.Append($"<c:title><c:tx><c:rich><a:bodyPr/><a:lstStyle/><a:p><a:pPr><a:defRPr sz=\"{(int)(c.FontSize * 120)}\" b=\"1\"/></a:pPr><a:r><a:rPr lang=\"en-GB\" sz=\"{(int)(c.FontSize * 120)}\" b=\"1\"><a:solidFill>{Color(c.TextColor)}</a:solidFill><a:latin typeface=\"{X(c.Font)}\"/></a:rPr><a:t>{X(c.Title!)}</a:t></a:r></a:p></c:rich></c:tx><c:overlay val=\"0\"/></c:title><c:autoTitleDeleted val=\"0\"/>");
        else sb.Append("<c:autoTitleDeleted val=\"1\"/>");
        sb.Append("<c:plotArea><c:layout/>");
        bool pie = c.Kind is ChartKind.Pie or ChartKind.Doughnut;
        string open = c.Kind switch
        {
            ChartKind.Bar => "<c:barChart><c:barDir val=\"bar\"/><c:grouping val=\"clustered\"/><c:varyColors val=\"0\"/>",
            ChartKind.Column => "<c:barChart><c:barDir val=\"col\"/><c:grouping val=\"clustered\"/><c:varyColors val=\"0\"/>",
            ChartKind.Line => "<c:lineChart><c:grouping val=\"standard\"/><c:varyColors val=\"0\"/>",
            ChartKind.Pie => "<c:pieChart><c:varyColors val=\"1\"/>",
            _ => "<c:doughnutChart><c:varyColors val=\"1\"/>",
        };
        sb.Append(open);
        int n = c.Categories.Count;
        for (int s = 0; s < c.Series.Count; s++)
        {
            var ser = c.Series[s];
            var color = c.Colors.Count > 0 ? c.Colors[s % c.Colors.Count] : Rgb.Parse("2563EB");
            sb.Append($"<c:ser><c:idx val=\"{s}\"/><c:order val=\"{s}\"/><c:tx><c:strRef><c:f>Sheet1!${Col(s)}$1</c:f><c:strCache><c:ptCount val=\"1\"/><c:pt idx=\"0\"><c:v>{X(ser.Name)}</c:v></c:pt></c:strCache></c:strRef></c:tx>");
            if (c.Kind == ChartKind.Line) sb.Append($"<c:spPr><a:ln w=\"{E(2.5)}\" cap=\"rnd\"><a:solidFill>{Color(color)}</a:solidFill><a:round/></a:ln></c:spPr><c:marker><c:symbol val=\"circle\"/><c:size val=\"6\"/><c:spPr><a:solidFill>{Color(color)}</a:solidFill></c:spPr></c:marker>");
            else if (!pie) sb.Append($"<c:spPr><a:solidFill>{Color(color)}</a:solidFill></c:spPr><c:invertIfNegative val=\"0\"/>");
            else
            {
                sb.Append($"<c:spPr><a:ln w=\"{E(1.5)}\"><a:solidFill>{Color(Rgb.White)}</a:solidFill></a:ln></c:spPr>");
                for (int i = 0; i < n; i++)
                    sb.Append($"<c:dPt><c:idx val=\"{i}\"/><c:bubble3D val=\"0\"/><c:spPr><a:solidFill>{Color(c.Colors.Count > 0 ? c.Colors[i % c.Colors.Count] : color)}</a:solidFill><a:ln w=\"{E(1.5)}\"><a:solidFill>{Color(Rgb.White)}</a:solidFill></a:ln></c:spPr></c:dPt>");
            }
            if (c.ShowValues)
                sb.Append($"<c:dLbls>{TxPr(c, c.FontSize * 0.9)}{(pie ? "" : c.Kind == ChartKind.Line ? "<c:dLblPos val=\"t\"/>" : "<c:dLblPos val=\"outEnd\"/>")}<c:showLegendKey val=\"0\"/><c:showVal val=\"{(pie ? 0 : 1)}\"/><c:showCatName val=\"0\"/><c:showSerName val=\"0\"/><c:showPercent val=\"{(pie ? 1 : 0)}\"/><c:showBubbleSize val=\"0\"/>{(pie ? "<c:showLeaderLines val=\"1\"/>" : "")}</c:dLbls>");
            sb.Append($"<c:cat><c:strRef><c:f>Sheet1!$A$2:$A${n + 1}</c:f><c:strCache><c:ptCount val=\"{n}\"/>");
            for (int i = 0; i < n; i++) sb.Append($"<c:pt idx=\"{i}\"><c:v>{X(c.Categories[i])}</c:v></c:pt>");
            sb.Append($"</c:strCache></c:strRef></c:cat><c:val><c:numRef><c:f>Sheet1!${Col(s)}$2:${Col(s)}${n + 1}</c:f><c:numCache><c:formatCode>General</c:formatCode><c:ptCount val=\"{n}\"/>");
            for (int i = 0; i < n && i < ser.Values.Count; i++) sb.Append($"<c:pt idx=\"{i}\"><c:v>{ser.Values[i].ToString(CultureInfo.InvariantCulture)}</c:v></c:pt>");
            sb.Append("</c:numCache></c:numRef></c:val>");
            if (c.Kind == ChartKind.Line) sb.Append("<c:smooth val=\"0\"/>");
            sb.Append("</c:ser>");
        }
        switch (c.Kind)
        {
            case ChartKind.Bar: case ChartKind.Column: sb.Append("<c:gapWidth val=\"70\"/><c:overlap val=\"-10\"/><c:axId val=\"500000001\"/><c:axId val=\"500000002\"/></c:barChart>"); break;
            case ChartKind.Line: sb.Append("<c:marker val=\"1\"/><c:axId val=\"500000001\"/><c:axId val=\"500000002\"/></c:lineChart>"); break;
            case ChartKind.Pie: sb.Append("<c:firstSliceAng val=\"0\"/></c:pieChart>"); break;
            default: sb.Append("<c:firstSliceAng val=\"0\"/><c:holeSize val=\"58\"/></c:doughnutChart>"); break;
        }
        if (!pie)
        {
            bool bar = c.Kind == ChartKind.Bar;
            var noLine = "<c:spPr><a:ln><a:noFill/></a:ln></c:spPr>";
            sb.Append($"<c:catAx><c:axId val=\"500000001\"/><c:scaling><c:orientation val=\"{(bar ? "maxMin" : "minMax")}\"/></c:scaling><c:delete val=\"0\"/><c:axPos val=\"{(bar ? "l" : "b")}\"/><c:numFmt formatCode=\"General\" sourceLinked=\"1\"/><c:majorTickMark val=\"none\"/><c:minorTickMark val=\"none\"/><c:tickLblPos val=\"nextTo\"/><c:spPr><a:ln w=\"{E(0.75)}\"><a:solidFill>{Color(c.TextColor, 0.35)}</a:solidFill></a:ln></c:spPr>{TxPr(c, c.FontSize)}<c:crossAx val=\"500000002\"/><c:crosses val=\"autoZero\"/><c:auto val=\"1\"/><c:lblAlgn val=\"ctr\"/><c:lblOffset val=\"100\"/><c:noMultiLvlLbl val=\"0\"/></c:catAx>");
            sb.Append($"<c:valAx><c:axId val=\"500000002\"/><c:scaling><c:orientation val=\"minMax\"/></c:scaling><c:delete val=\"0\"/><c:axPos val=\"{(bar ? "b" : "l")}\"/><c:majorGridlines><c:spPr><a:ln w=\"{E(0.5)}\"><a:solidFill>{Color(c.TextColor, 0.12)}</a:solidFill></a:ln></c:spPr></c:majorGridlines><c:numFmt formatCode=\"General\" sourceLinked=\"1\"/><c:majorTickMark val=\"none\"/><c:minorTickMark val=\"none\"/><c:tickLblPos val=\"nextTo\"/>{noLine}{TxPr(c, c.FontSize * 0.9)}<c:crossAx val=\"500000001\"/><c:crosses val=\"{(bar ? "autoZero" : "autoZero")}\"/><c:crossBetween val=\"between\"/></c:valAx>");
        }
        sb.Append("</c:plotArea>");
        if (pie || c.Series.Count > 1) sb.Append($"<c:legend><c:legendPos val=\"{(pie ? "r" : "b")}\"/><c:overlay val=\"0\"/>{TxPr(c, c.FontSize)}</c:legend>");
        sb.Append("<c:plotVisOnly val=\"1\"/><c:dispBlanksAs val=\"gap\"/></c:chart>");
        sb.Append($"<c:spPr><a:noFill/><a:ln><a:noFill/></a:ln></c:spPr>{TxPr(c, c.FontSize)}");
        sb.Append($"<c:externalData r:id=\"{wbRid}\"><c:autoUpdate val=\"0\"/></c:externalData></c:chartSpace>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ masters, notes, theme

    private static string MasterXml(PptxTheme t) =>
        $"<p:sldMaster {Ns}><p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg><p:spTree>{GroupHeader()}</p:spTree></p:cSld>" +
        "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
        "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>" +
        "<p:txStyles><p:titleStyle><a:lvl1pPr algn=\"l\"><a:defRPr sz=\"4000\"><a:solidFill><a:schemeClr val=\"tx1\"/></a:solidFill><a:latin typeface=\"+mj-lt\"/></a:defRPr></a:lvl1pPr></p:titleStyle>" +
        "<p:bodyStyle><a:lvl1pPr marL=\"0\" indent=\"0\"><a:defRPr sz=\"2000\"><a:solidFill><a:schemeClr val=\"tx1\"/></a:solidFill><a:latin typeface=\"+mn-lt\"/></a:defRPr></a:lvl1pPr></p:bodyStyle>" +
        "<p:otherStyle><a:lvl1pPr><a:defRPr sz=\"1800\"><a:latin typeface=\"+mn-lt\"/></a:defRPr></a:lvl1pPr></p:otherStyle></p:txStyles></p:sldMaster>";

    internal static string NotesMasterXml() =>
        $"<p:notesMaster {Ns}><p:cSld><p:bg><p:bgRef idx=\"1001\"><a:schemeClr val=\"bg1\"/></p:bgRef></p:bg><p:spTree>{GroupHeader()}" +
        "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Slide Image Placeholder 1\"/><p:cNvSpPr><a:spLocks noGrp=\"1\" noRot=\"1\" noChangeAspect=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"sldImg\" idx=\"2\"/></p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"685800\" y=\"1143000\"/><a:ext cx=\"5486400\" cy=\"3086100\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/><a:ln w=\"12700\"><a:solidFill><a:prstClr val=\"black\"/></a:solidFill></a:ln></p:spPr></p:sp>" +
        "<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Notes Placeholder 2\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"body\" sz=\"quarter\" idx=\"3\"/></p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"685800\" y=\"4400550\"/><a:ext cx=\"5486400\" cy=\"3600450\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr><p:txBody><a:bodyPr vert=\"horz\" lIns=\"91440\" tIns=\"45720\" rIns=\"91440\" bIns=\"45720\" rtlCol=\"0\"/><a:lstStyle/><a:p><a:pPr lvl=\"0\"/><a:r><a:rPr lang=\"en-GB\"/><a:t>Notes</a:t></a:r></a:p></p:txBody></p:sp>" +
        "</p:spTree></p:cSld><p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
        "<p:notesStyle><a:lvl1pPr marL=\"0\" algn=\"l\" defTabSz=\"914400\" rtl=\"0\" eaLnBrk=\"1\" latinLnBrk=\"0\" hangingPunct=\"1\"><a:defRPr sz=\"1200\" kern=\"1200\"><a:solidFill><a:schemeClr val=\"tx1\"/></a:solidFill><a:latin typeface=\"+mn-lt\"/><a:ea typeface=\"+mn-ea\"/><a:cs typeface=\"+mn-cs\"/></a:defRPr></a:lvl1pPr></p:notesStyle></p:notesMaster>";

    internal static string NotesXml(string notes)
    {
        var paras = string.Concat(notes.Replace("\r", "").Split('\n').Select(l => $"<a:p><a:r><a:rPr lang=\"en-GB\" dirty=\"0\"/><a:t>{X(l)}</a:t></a:r></a:p>"));
        return $"<p:notes {Ns}><p:cSld><p:spTree>{GroupHeader()}" +
               "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Slide Image Placeholder 1\"/><p:cNvSpPr><a:spLocks noGrp=\"1\" noRot=\"1\" noChangeAspect=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"sldImg\"/></p:nvPr></p:nvSpPr><p:spPr/></p:sp>" +
               $"<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Notes Placeholder 2\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"body\" idx=\"1\"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/>{paras}</p:txBody></p:sp>" +
               "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:notes>";
    }

    internal static string ThemeXml(PptxTheme t)
    {
        string C(string name, Rgb c) => $"<a:{name}><a:srgbClr val=\"{c.Hex}\"/></a:{name}>";
        var acc = t.Accents.Length >= 6 ? t.Accents : t.Accents.Concat(Enumerable.Repeat(Rgb.Parse("888888"), 6)).Take(6).ToArray();
        string fill(string clr) => $"<a:solidFill><a:schemeClr val=\"{clr}\"/></a:solidFill>";
        return $"<a:theme xmlns:a=\"{NsA}\" name=\"{X(t.Name)}\"><a:themeElements><a:clrScheme name=\"{X(t.Name)}\">" +
               $"<a:dk1><a:srgbClr val=\"{t.Dark1.Hex}\"/></a:dk1><a:lt1><a:srgbClr val=\"{t.Light1.Hex}\"/></a:lt1>{C("dk2", t.Dark2)}{C("lt2", t.Light2)}" +
               string.Concat(acc.Select((c, i) => C("accent" + (i + 1), c))) + C("hlink", acc[0]) + C("folHlink", acc[4]) + "</a:clrScheme>" +
               $"<a:fontScheme name=\"{X(t.Name)}\"><a:majorFont><a:latin typeface=\"{X(t.HeadingFont)}\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont><a:minorFont><a:latin typeface=\"{X(t.BodyFont)}\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont></a:fontScheme>" +
               "<a:fmtScheme name=\"PDF Studio\"><a:fillStyleLst>" + fill("phClr") + fill("phClr") + fill("phClr") + "</a:fillStyleLst>" +
               "<a:lnStyleLst><a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"12700\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln><a:ln w=\"19050\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln></a:lnStyleLst>" +
               "<a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>" +
               "<a:bgFillStyleLst>" + fill("phClr") + fill("phClr") + fill("phClr") + "</a:bgFillStyleLst></a:fmtScheme></a:themeElements><a:objectDefaults/><a:extraClrSchemeLst/></a:theme>";
    }
}
