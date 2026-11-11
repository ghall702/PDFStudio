using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace PdfStudio.Core.Conversion;

/// <summary>
/// Writes a <see cref="DocModel"/> as a genuine editable .docx: real paragraphs with Heading styles, Word lists,
/// tables and embedded pictures. In preserve-layout mode each block is an absolutely positioned frame on a page of
/// the original size (still editable text, not an image).
/// </summary>
public static class DocxWriter
{
    private const int TwipsPerPoint = 20;
    private const long EmuPerPoint = 12700;

    public static void Write(DocModel model, string path, WordLayoutMode mode = WordLayoutMode.EditableFlow, string bodyFont = "Calibri", float bodySize = 11)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        Write(model, fs, mode, bodyFont, bodySize);
    }

    public static void Write(DocModel model, Stream stream, WordLayoutMode mode = WordLayoutMode.EditableFlow, string bodyFont = "Calibri", float bodySize = 11)
    {
        using var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        AddStyles(main, bodyFont, bodySize);
        AddNumbering(main);
        doc.PackageProperties.Title = model.Title;
        doc.PackageProperties.Creator = "PDF Studio";
        var body = main.Document.Body!;
        uint imageId = 1;

        for (int s = 0; s < model.Sections.Count; s++)
        {
            var sec = model.Sections[s];
            foreach (var block in sec.Blocks)
            {
                bool positioned = mode == WordLayoutMode.PreserveLayout && block.Position != null;
                switch (block)
                {
                    case ParagraphBlock p: body.Append(Paragraph(p, positioned)); break;
                    case TableBlock t: body.Append(Table(t, positioned ? t.Position : null)); if (!positioned) body.Append(new Paragraph()); break;
                    case ImageBlock img when img.Data.Length > 0: body.Append(Picture(main, img, imageId++, positioned)); break;
                    case PageBreakBlock: body.Append(new Paragraph(new Run(new Break { Type = BreakValues.Page }))); break;
                }
            }
            var sectPr = SectionProps(sec, mode);
            if (s < model.Sections.Count - 1)
            {
                // Section break: sectPr inside the last paragraph of the section.
                body.Append(new Paragraph(new ParagraphProperties(sectPr)));
            }
            else body.Append(sectPr);
        }
        if (model.Sections.Count == 0) body.Append(new Paragraph());
        main.Document.Save();
    }

    private static SectionProperties SectionProps(DocSection sec, WordLayoutMode mode)
    {
        float w = sec.WidthPt > 0 ? sec.WidthPt : 595.3f, h = sec.HeightPt > 0 ? sec.HeightPt : 841.9f;
        int margin = mode == WordLayoutMode.PreserveLayout ? 0 : 1134; // 2 cm
        var sp = new SectionProperties(
            new SectionType { Val = SectionMarkValues.NextPage },
            new PageSize { Width = (UInt32Value)(uint)(w * TwipsPerPoint), Height = (UInt32Value)(uint)(h * TwipsPerPoint), Orient = w > h ? PageOrientationValues.Landscape : PageOrientationValues.Portrait },
            new PageMargin { Top = margin, Bottom = margin, Left = (UInt32Value)(uint)margin, Right = (UInt32Value)(uint)margin, Header = 0, Footer = 0, Gutter = 0 });
        return sp;
    }

    private static Paragraph Paragraph(ParagraphBlock p, bool positioned)
    {
        var props = new ParagraphProperties();
        if (p.HeadingLevel > 0) props.Append(new ParagraphStyleId { Val = "Heading" + Math.Clamp(p.HeadingLevel, 1, 4) });
        else if (p.ListLevel >= 0) props.Append(new ParagraphStyleId { Val = "ListParagraph" });
        if (p.ListLevel >= 0)
            props.Append(new NumberingProperties(new NumberingLevelReference { Val = Math.Clamp(p.ListLevel, 0, 8) }, new NumberingId { Val = p.Numbered ? 2 : 1 }));
        if (positioned && p.Position is { } pos)
        {
            props.Append(new FrameProperties
            {
                // Word's font metrics differ from the source: give frames slack so lines don't re-wrap.
                Width = ((int)(Math.Max(pos.Width * 1.18 + 12, 24) * TwipsPerPoint)).ToString(),
                X = ((int)(pos.X * TwipsPerPoint)).ToString(), Y = ((int)(pos.Y * TwipsPerPoint)).ToString(),
                HorizontalPosition = HorizontalAnchorValues.Page, VerticalPosition = VerticalAnchorValues.Page,
                Wrap = TextWrappingValues.Around, HorizontalSpace = "0", VerticalSpace = "0",
            });
            props.Append(new SpacingBetweenLines { Before = "0", After = "0" });
        }
        if (p.Alignment == "center") props.Append(new Justification { Val = JustificationValues.Center });
        else if (p.Alignment == "right") props.Append(new Justification { Val = JustificationValues.Right });
        else if (p.Alignment == "both") props.Append(new Justification { Val = JustificationValues.Both });
        var para = new Paragraph(props);
        foreach (var s in p.Spans) para.Append(MakeRun(s));
        return para;
    }

    private static OpenXmlElement MakeRun(TextSpan s)
    {
        var rp = new RunProperties();
        if (!string.IsNullOrEmpty(s.Font)) rp.Append(new RunFonts { Ascii = s.Font, HighAnsi = s.Font, ComplexScript = s.Font, EastAsia = s.Font });
        if (s.Bold) rp.Append(new Bold());
        if (s.Italic) rp.Append(new Italic());
        if (!string.IsNullOrEmpty(s.ColorHex)) rp.Append(new Color { Val = s.ColorHex.TrimStart('#') });
        if (s.SizePt is { } sz && sz > 0) rp.Append(new FontSize { Val = ((int)Math.Round(sz * 2)).ToString() });
        if (s.Link != null) rp.Append(new Underline { Val = UnderlineValues.Single }, new Color { Val = "0563C1" });
        var run = new Run(rp, new Text(Clean(s.Text)) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    /// <summary>Removes characters that are illegal in XML.</summary>
    private static string Clean(string s) => new(s.Where(c => c == '\t' || c == '\n' || c >= 0x20 && c != 0xFFFE && c != 0xFFFF && !char.IsSurrogate(c) || char.IsSurrogate(c)).ToArray());

    private static Table Table(TableBlock t, Placement? pos)
    {
        var table = new Table();
        var tp = new TableProperties(
            new TableStyle { Val = "TableGrid" },
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = pos == null ? "5000" : "0" },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" }, new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" }, new RightBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" }, new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "BFBFBF" }));
        if (pos != null)
            tp.Append(new TablePositionProperties
            {
                HorizontalAnchor = HorizontalAnchorValues.Page, VerticalAnchor = VerticalAnchorValues.Page,
                TablePositionX = (int)(pos.X * TwipsPerPoint), TablePositionY = (int)(pos.Y * TwipsPerPoint),
            });
        table.Append(tp);
        int cols = t.Rows.Count == 0 ? 0 : t.Rows.Max(r => r.Count);
        var grid = new TableGrid();
        int colW = pos != null ? (int)(pos.Width * TwipsPerPoint / Math.Max(1, cols)) : 9000 / Math.Max(1, cols);
        for (int c = 0; c < cols; c++) grid.Append(new GridColumn { Width = colW.ToString() });
        table.Append(grid);
        for (int r = 0; r < t.Rows.Count; r++)
        {
            var row = new TableRow();
            if (r == 0 && t.HeaderRow) row.Append(new TableRowProperties(new TableHeader()));
            for (int c = 0; c < cols; c++)
            {
                var text = c < t.Rows[r].Count ? t.Rows[r][c] : "";
                var run = new Run(new Text(Clean(text)) { Space = SpaceProcessingModeValues.Preserve });
                if (r == 0 && t.HeaderRow) run.PrependChild(new RunProperties(new Bold()));
                var cell = new TableCell(new TableCellProperties(new TableCellWidth { Type = TableWidthUnitValues.Dxa, Width = colW.ToString() }),
                    new Paragraph(new ParagraphProperties(new SpacingBetweenLines { Before = "40", After = "40" }), run));
                row.Append(cell);
            }
            table.Append(row);
        }
        return table;
    }

    private static Paragraph Picture(MainDocumentPart main, ImageBlock img, uint id, bool positioned)
    {
        var type = img.ContentType.Contains("jpeg") || img.ContentType.Contains("jpg") ? ImagePartType.Jpeg : ImagePartType.Png;
        var part = main.AddImagePart(type);
        using (var ms = new MemoryStream(img.Data)) part.FeedData(ms);
        var rid = main.GetIdOfPart(part);
        float wPt = img.WidthPt > 0 ? img.WidthPt : Math.Min(450, img.PixelWidth * 0.75f);
        float hPt = img.PixelWidth > 0 ? wPt * img.PixelHeight / img.PixelWidth : wPt * 0.66f;
        if (positioned && img.Position is { } pp) { wPt = pp.Width; hPt = pp.Height; }
        long cx = (long)(wPt * EmuPerPoint), cy = (long)(hPt * EmuPerPoint);
        var graphic = new A.Graphic(new A.GraphicData(
            new PIC.Picture(
                new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = id, Name = $"Picture {id}", Description = img.AltText ?? "" }, new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(new A.Blip { Embed = rid }, new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" });
        OpenXmlElement drawingChild;
        if (positioned && img.Position is { } pos)
        {
            drawingChild = new DW.Anchor(
                new DW.SimplePosition { X = 0, Y = 0 },
                new DW.HorizontalPosition(new DW.PositionOffset(((long)(pos.X * EmuPerPoint)).ToString())) { RelativeFrom = DW.HorizontalRelativePositionValues.Page },
                new DW.VerticalPosition(new DW.PositionOffset(((long)(pos.Y * EmuPerPoint)).ToString())) { RelativeFrom = DW.VerticalRelativePositionValues.Page },
                new DW.Extent { Cx = cx, Cy = cy }, new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
                new DW.WrapNone(), new DW.DocProperties { Id = id, Name = $"Picture {id}" }, new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }), graphic)
            { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0, SimplePos = false, RelativeHeight = 1, BehindDoc = true, Locked = false, LayoutInCell = true, AllowOverlap = true };
        }
        else
        {
            drawingChild = new DW.Inline(new DW.Extent { Cx = cx, Cy = cy }, new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
                new DW.DocProperties { Id = id, Name = $"Picture {id}", Description = img.AltText ?? "" },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }), graphic)
            { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0 };
        }
        return new Paragraph(new Run(new Drawing(drawingChild)));
    }

    private static void AddStyles(MainDocumentPart main, string font, float size)
    {
        var part = main.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles();
        styles.Append(new DocDefaults(
            new RunPropertiesDefault(new RunPropertiesBaseStyle(new RunFonts { Ascii = font, HighAnsi = font, ComplexScript = font, EastAsia = font }, new FontSize { Val = ((int)(size * 2)).ToString() }, new Languages { Val = "en-GB" })),
            new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(new SpacingBetweenLines { After = "120", Line = "264", LineRule = LineSpacingRuleValues.Auto }))));
        styles.Append(new Style(new StyleName { Val = "Normal" }, new PrimaryStyle()) { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true });
        (string id, int sz, string color, int before)[] heads = { ("Heading1", 32, "1F3864", 360), ("Heading2", 26, "2F5496", 240), ("Heading3", 24, "2F5496", 200), ("Heading4", 22, "2F5496", 160) };
        for (int i = 0; i < heads.Length; i++)
        {
            var (id, sz, color, before) = heads[i];
            styles.Append(new Style(
                new StyleName { Val = "heading " + (i + 1) }, new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" }, new PrimaryStyle(),
                new StyleParagraphProperties(new KeepNext(), new SpacingBetweenLines { Before = before.ToString(), After = "80" }, new OutlineLevel { Val = i }),
                new StyleRunProperties(new Bold(), new Color { Val = color }, new FontSize { Val = sz.ToString() }))
            { Type = StyleValues.Paragraph, StyleId = id });
        }
        styles.Append(new Style(new StyleName { Val = "List Paragraph" }, new BasedOn { Val = "Normal" }, new StyleParagraphProperties(new Indentation { Left = "720" }, new ContextualSpacing()))
        { Type = StyleValues.Paragraph, StyleId = "ListParagraph" });
        styles.Append(new Style(new StyleName { Val = "Table Grid" }) { Type = StyleValues.Table, StyleId = "TableGrid" });
        part.Styles = styles;
    }

    private static void AddNumbering(MainDocumentPart main)
    {
        var part = main.AddNewPart<NumberingDefinitionsPart>();
        var numbering = new Numbering();
        AbstractNum Make(int id, bool numbered)
        {
            var an = new AbstractNum { AbstractNumberId = id };
            an.Append(new MultiLevelType { Val = MultiLevelValues.HybridMultilevel });
            string[] bullets = { "•", "◦", "▪" };
            for (int l = 0; l < 9; l++)
            {
                var lvl = new Level { LevelIndex = l };
                lvl.Append(new StartNumberingValue { Val = 1 });
                lvl.Append(new NumberingFormat { Val = numbered ? (l % 3 == 0 ? NumberFormatValues.Decimal : l % 3 == 1 ? NumberFormatValues.LowerLetter : NumberFormatValues.LowerRoman) : NumberFormatValues.Bullet });
                lvl.Append(new LevelText { Val = numbered ? $"%{l + 1}." : bullets[l % 3] });
                lvl.Append(new LevelJustification { Val = LevelJustificationValues.Left });
                lvl.Append(new PreviousParagraphProperties(new Indentation { Left = (720 + l * 360).ToString(), Hanging = "360" }));
                an.Append(lvl);
            }
            return an;
        }
        numbering.Append(Make(0, false), Make(1, true));
        numbering.Append(new NumberingInstance(new AbstractNumId { Val = 0 }) { NumberID = 1 });
        numbering.Append(new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 2 });
        part.Numbering = numbering;
    }
}
