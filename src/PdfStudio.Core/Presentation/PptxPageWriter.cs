using PdfStudio.Core.Conversion;

namespace PdfStudio.Core.Presentation;

/// <summary>PDF → PowerPoint (non-AI): one slide per page, editable text boxes and pictures at their PDF positions.</summary>
public static class PptxPageWriter
{
    public static void Write(DocModel model, string path)
    {
        var slides = new List<SlideScene>();
        foreach (var sec in model.Sections)
        {
            float pw = sec.WidthPt > 0 ? sec.WidthPt : 960, ph = sec.HeightPt > 0 ? sec.HeightPt : 540;
            // Slide keeps the page's proportions (PowerPoint allows 1–56 in per side).
            double scale = Math.Min(960 / pw, 720 / ph);
            if (pw * scale < 72) scale = 72 / pw;
            var scene = new SlideScene { Width = pw * scale, Height = ph * scale };
            foreach (var b in sec.Blocks)
            {
                if (b.Position is not { } pos) continue;
                switch (b)
                {
                    case ImageBlock img:
                        scene.Elements.Add(new ImageElement { X = pos.X * scale, Y = pos.Y * scale, W = pos.Width * scale, H = pos.Height * scale, Data = img.Data, ContentType = img.ContentType, AltText = img.AltText });
                        break;
                    case ParagraphBlock p when p.Text.Trim().Length > 0:
                        var size = (p.Spans.FirstOrDefault()?.SizePt ?? 11) * scale;
                        scene.Elements.Add(new ShapeElement
                        {
                            X = pos.X * scale - 2, Y = pos.Y * scale - 2, W = pos.Width * scale + 8, H = pos.Height * scale + 4,
                            Text = new TextBody
                            {
                                Font = p.Spans.FirstOrDefault()?.Font ?? "Calibri", Size = Math.Round(size * 2) / 2, InsetPt = 1,
                                Paragraphs = { new TextParagraph { Runs = p.Spans.Select(s => new Run(s.Text, s.Bold, s.Italic)).ToList(), SpaceAfterPt = 0, LineSpacing = 0.95,
                                    Align = p.Alignment == "center" ? TextAlignment.Center : TextAlignment.Left } },
                            },
                        });
                        break;
                    case TableBlock t:
                        scene.Elements.Add(new TableElement { X = pos.X * scale, Y = pos.Y * scale, W = pos.Width * scale, H = pos.Height * scale, Rows = t.Rows, Size = 10 * scale, HeaderFill = Rgb.Parse("E5E7EB"), HeaderText = Rgb.Black });
                        break;
                }
            }
            slides.Add(scene);
        }
        PptxWriter.Write(slides, path, title: model.Title);
    }
}
