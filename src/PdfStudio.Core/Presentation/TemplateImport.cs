using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace PdfStudio.Core.Presentation;

public sealed record TemplateLayout(string Name, string Type, string PartUri, (double x, double y, double w, double h)? TitleBox, (double x, double y, double w, double h)? BodyBox);

public sealed record ImportedTemplate(string Path, string Name, DesignSpec Design, IReadOnlyList<TemplateLayout> Layouts, double Width, double Height, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads a .pptx/.potx: theme colours and fonts (→ a DesignSpec so generated shapes match the branding), slide size,
/// and the slide layouts with their title/body placeholder areas.
/// </summary>
public static class TemplateImporter
{
    private static readonly XNamespace A = PptxWriter.NsA, P = PptxWriter.NsP, R = PptxWriter.NsR;

    public static ImportedTemplate Read(string path)
    {
        var warnings = new List<string>();
        using var pkg = PresentationDocument.Open(path, false);
        var pres = pkg.PresentationPart ?? throw new InvalidOperationException("This file has no presentation part.");
        var presXml = XDocument.Load(pres.GetStream());
        var sz = presXml.Root!.Element(P + "sldSz");
        double w = sz != null ? long.Parse(sz.Attribute("cx")!.Value) / 12700.0 : 960, h = sz != null ? long.Parse(sz.Attribute("cy")!.Value) / 12700.0 : 540;
        var master = pres.SlideMasterParts.FirstOrDefault() ?? throw new InvalidOperationException("The template has no slide master.");
        var theme = master.ThemePart != null ? XDocument.Load(master.ThemePart.GetStream()) : null;
        Rgb Clr(string name, string fallback)
        {
            var el = theme?.Descendants(A + "clrScheme").FirstOrDefault()?.Element(A + name);
            var v = el?.Element(A + "srgbClr")?.Attribute("val")?.Value ?? el?.Element(A + "sysClr")?.Attribute("lastClr")?.Value;
            return Rgb.Parse(v ?? fallback);
        }
        string Font(string which, string fallback)
        {
            var f = theme?.Descendants(A + which).FirstOrDefault()?.Element(A + "latin")?.Attribute("typeface")?.Value;
            return string.IsNullOrWhiteSpace(f) ? fallback : f;
        }
        var dk1 = Clr("dk1", "000000"); var lt1 = Clr("lt1", "FFFFFF"); var dk2 = Clr("dk2", "1F2937"); var lt2 = Clr("lt2", "F3F4F6");
        var acc = Enumerable.Range(1, 6).Select(i => Clr("accent" + i, "2563EB")).ToList();
        var design = PresentationGenerator.EnsureContrast(new DesignSpec
        {
            Id = "template", Name = System.IO.Path.GetFileNameWithoutExtension(path), Category = "Imported template",
            Background = lt1, Surface = lt2, Text = dk1, MutedText = dk1.Mix(lt1, 0.4), Primary = acc[0], Secondary = acc[1], Accent = acc[2],
            FeatureBackground = dk2, FeatureText = lt1, HeadingFont = Font("majorFont", "Calibri Light"), BodyFont = Font("minorFont", "Calibri"),
            Decor = DecorStyle.None, ChartColors = acc, Margin = Math.Max(36, w * 0.055),
        });

        var layouts = new List<TemplateLayout>();
        foreach (var lp in master.SlideLayoutParts)
        {
            var x = XDocument.Load(lp.GetStream());
            var type = x.Root!.Attribute("type")?.Value ?? "cust";
            var name = x.Root.Element(P + "cSld")?.Attribute("name")?.Value ?? type;
            (double, double, double, double)? Box(params string[] phTypes)
            {
                var sp = x.Descendants(P + "sp").FirstOrDefault(s =>
                {
                    var ph = s.Descendants(P + "ph").FirstOrDefault();
                    if (ph == null) return false;
                    var t = ph.Attribute("type")?.Value ?? "body";
                    return phTypes.Contains(t);
                });
                var off = sp?.Descendants(A + "off").FirstOrDefault(); var ext = sp?.Descendants(A + "ext").FirstOrDefault();
                if (off == null || ext == null) return null;
                return (long.Parse(off.Attribute("x")!.Value) / 12700.0, long.Parse(off.Attribute("y")!.Value) / 12700.0, long.Parse(ext.Attribute("cx")!.Value) / 12700.0, long.Parse(ext.Attribute("cy")!.Value) / 12700.0);
            }
            layouts.Add(new TemplateLayout(name, type, lp.Uri.ToString(), Box("title", "ctrTitle"), Box("body", "obj", "subTitle")));
        }
        if (!layouts.Any(l => l.Type is "title" or "ctrTitle")) warnings.Add("The template has no title-slide layout; a generic one is used.");
        if (!layouts.Any(l => l.TitleBox != null && l.Type is "obj" or "titleOnly" or "tx")) warnings.Add("No “Title and Content” layout found; content slides use the blank layout with the template's theme.");
        if (theme == null) warnings.Add("The template has no theme; default colours are used.");
        return new ImportedTemplate(path, design.Name, design, layouts, w, h, warnings);
    }
}

/// <summary>
/// Writes generated slides into a copy of a user's template: existing slides are removed, each new slide is linked to
/// the most suitable layout, titles go into the layout's title placeholder (so the template's title styling and
/// master branding apply), and content is added as editable shapes inside the layout's content area.
/// </summary>
public static class TemplateDeckWriter
{
    private static readonly XNamespace A = PptxWriter.NsA, P = PptxWriter.NsP, R = PptxWriter.NsR;

    private static NotesMasterPart CreateNotesMaster(PresentationPart pres, XDocument presXml, ImportedTemplate t)
    {
        var nm = pres.AddNewPart<NotesMasterPart>();
        var th = nm.AddNewPart<ThemePart>();
        PptxWriter.Feed(th, PptxWriter.ThemeXml(t.Design.ToTheme() with { Name = "Notes" }));
        PptxWriter.Feed(nm, PptxWriter.NotesMasterXml());
        var list = new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", pres.GetIdOfPart(nm))));
        presXml.Root!.Element(P + "sldMasterIdLst")!.AddAfterSelf(list);
        return nm;
    }

    public static TemplateLayout PickLayout(ImportedTemplate t, string slideLayout)
    {
        IEnumerable<TemplateLayout> Of(params string[] types) => t.Layouts.Where(l => types.Contains(l.Type));
        var pick = slideLayout switch
        {
            SlideLayouts.Title => Of("title", "ctrTitle").FirstOrDefault(),
            SlideLayouts.Section => Of("secHead").FirstOrDefault(),
            SlideLayouts.FullImage or SlideLayouts.Quote => Of("blank").FirstOrDefault(),
            _ => Of("titleOnly").FirstOrDefault() ?? Of("obj", "tx").FirstOrDefault(),
        };
        return pick ?? Of("titleOnly", "obj", "tx").FirstOrDefault() ?? Of("blank").FirstOrDefault() ?? t.Layouts.First();
    }

    public static void Write(ImportedTemplate t, IReadOnlyList<SlideContent> slides, string output, PresentationOptions o)
    {
        File.Copy(t.Path, output, true);
        using var pkg = PresentationDocument.Open(output, true);
        if (pkg.DocumentType == DocumentFormat.OpenXml.PresentationDocumentType.Template)
            pkg.ChangeDocumentType(DocumentFormat.OpenXml.PresentationDocumentType.Presentation);
        var pres = pkg.PresentationPart!;
        XDocument presXml;
        using (var ps = pres.GetStream()) presXml = XDocument.Load(ps);
        var idList = presXml.Root!.Element(P + "sldIdLst");
        // Remove the template's own slides.
        if (idList != null)
        {
            foreach (var id in idList.Elements(P + "sldId").ToList())
            {
                var rid = id.Attribute(R + "id")!.Value;
                if (pres.GetPartById(rid) is SlidePart sp) pres.DeletePart(sp);
                id.Remove();
            }
        }
        else
        {
            idList = new XElement(P + "sldIdLst");
            var after = presXml.Root.Element(P + "notesMasterIdLst") ?? presXml.Root.Element(P + "sldMasterIdLst");
            after!.AddAfterSelf(idList);
        }
        var master = pres.SlideMasterParts.First();
        var design = t.Design;
        // The template supplies backgrounds: "feature" slides use the normal text colour on the template's own background.
        var composer = new SlideComposer(design with { Decor = DecorStyle.None, FeatureBackground = design.Background, FeatureText = design.Text, BackgroundStyle = BackgroundStyle.Solid }, t.Width, t.Height);
        uint sid = 256;
        int n = 0;
        foreach (var content in slides)
        {
            n++;
            var layoutInfo = PickLayout(t, content.Layout);
            var layoutPart = master.SlideLayoutParts.First(l => l.Uri.ToString() == layoutInfo.PartUri);
            var scene = composer.Compose(content, n, slides.Count, o.References == ReferenceMode.SourcePageReferences);
            var slidePart = pres.AddNewPart<SlidePart>();
            slidePart.AddPart(layoutPart);
            // Title → layout placeholder; everything else stays as scene shapes. The template's background shows through.
            var titleEl = scene.Elements.OfType<ShapeElement>().FirstOrDefault(e => e.Name == "Title");
            string? ph = null;
            if (titleEl != null && layoutInfo.TitleBox != null)
            {
                scene.Elements.Remove(titleEl);
                string type = layoutInfo.Type is "title" or "ctrTitle" ? "ctrTitle" : "title";
                ph = $"<p:sp><p:nvSpPr><p:cNvPr id=\"900\" name=\"Title\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"{type}\"/></p:nvPr></p:nvSpPr><p:spPr/>" +
                     $"<p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang=\"en-GB\" dirty=\"0\"/><a:t>{PptxWriter.X(content.Title)}</a:t></a:r></a:p></p:txBody></p:sp>";
                // Content below the template's title area.
                double titleBottom = layoutInfo.TitleBox.Value.y + layoutInfo.TitleBox.Value.h;
                for (int i = 0; i < scene.Elements.Count; i++)
                {
                    var e = scene.Elements[i];
                    if (e.Name is "Rule" or "Footer" or "Panel" or "Scrim" or "Banner" or "Accent") { scene.Elements.RemoveAt(i--); continue; }
                    if (e.Y >= titleBottom) continue;
                    double ny = titleBottom + 8, nh = e.H - (ny - e.Y);
                    if (nh < 30) { ny = titleBottom + 8; nh = Math.Max(30, Math.Min(e.H, t.Height - ny - 20)); }
                    scene.Elements[i] = e switch
                    {
                        ImageElement im => im with { Y = ny, H = nh, Crop = ImageElement.CoverCrop(im.PixelWidth, im.PixelHeight, im.W, nh) },
                        _ => e with { Y = ny, H = nh },
                    };
                }
            }
            scene.Background = null!;
            PptxWriter.Feed(slidePart, PptxWriter.SlideXml(scene, slidePart, ph).Replace("<p:bg><p:bgPr><a:noFill/><a:effectLst/></p:bgPr></p:bg>", ""));
            idList.Add(new XElement(P + "sldId", new XAttribute("id", sid++), new XAttribute(R + "id", pres.GetIdOfPart(slidePart))));
            if (!string.IsNullOrWhiteSpace(scene.Notes))
            {
                var nm = pres.NotesMasterPart ?? CreateNotesMaster(pres, presXml, t);
                var notes = slidePart.AddNewPart<NotesSlidePart>();
                notes.AddPart(nm);
                notes.AddPart(slidePart);
                PptxWriter.Feed(notes, PptxWriter.NotesXml(scene.Notes!));
            }
        }
        using (var s = pres.GetStream(FileMode.Create)) presXml.Save(s);
    }
}
