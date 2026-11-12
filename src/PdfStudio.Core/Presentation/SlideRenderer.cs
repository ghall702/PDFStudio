using SkiaSharp;

namespace PdfStudio.Core.Presentation;

/// <summary>
/// Draws a slide scene with Skia for the wizard's previews and for visual validation. Uses the same geometry and
/// text wrapping as the PPTX writer's input, so what you preview is what gets exported.
/// </summary>
public static class SlideRenderer
{
    public static SKBitmap Render(SlideScene s, int pixelWidth)
    {
        float scale = (float)(pixelWidth / s.Width);
        var bmp = new SKBitmap((int)Math.Round(s.Width * scale), (int)Math.Round(s.Height * scale), SKColorType.Bgra8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        c.Scale(scale);
        DrawFill(c, SKRect.Create(0, 0, (float)s.Width, (float)s.Height), s.Background, null);
        if (s.BackgroundImage != null) using (var bi = SKBitmap.Decode(s.BackgroundImage)) if (bi != null) c.DrawBitmap(bi, SKRect.Create(0, 0, (float)s.Width, (float)s.Height));
        foreach (var e in s.Elements)
        {
            c.Save();
            var r = SKRect.Create((float)e.X, (float)e.Y, (float)e.W, (float)e.H);
            if (Math.Abs(e.Rotation) > 0.01) c.RotateDegrees((float)e.Rotation, r.MidX, r.MidY);
            switch (e)
            {
                case ShapeElement sh: DrawShape(c, sh, r); break;
                case ImageElement im: DrawImage(c, im, r); break;
                case TableElement t: DrawTable(c, t, r); break;
                case ChartElement ch: DrawChart(c, ch, r); break;
            }
            c.Restore();
        }
        return bmp;
    }

    public static byte[] RenderPng(SlideScene s, int width)
    {
        using var b = Render(s, width);
        using var img = SKImage.FromBitmap(b);
        return img.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private static SKColor C(Rgb c, double a = 1) => new(c.R, c.G, c.B, (byte)Math.Clamp(a * 255, 0, 255));

    private static void DrawFill(SKCanvas c, SKRect r, Fill? f, SKPath? path)
    {
        if (f == null) return;
        using var p = new SKPaint { IsAntialias = true, Color = C(f.Color, f.Opacity) };
        if (f.GradientTo is { } to)
        {
            double a = f.GradientAngle * Math.PI / 180;
            var dx = (float)(Math.Cos(a) * r.Width / 2); var dy = (float)(Math.Sin(a) * r.Height / 2);
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(r.MidX - dx, r.MidY - dy), new SKPoint(r.MidX + dx, r.MidY + dy),
                new[] { C(f.Color, f.Opacity), C(to, f.GradientToOpacity ?? f.Opacity) }, SKShaderTileMode.Clamp);
        }
        if (path != null) c.DrawPath(path, p); else c.DrawRect(r, p);
    }

    private static SKPath ShapePath(ShapeKind k, SKRect r, double corner)
    {
        var p = new SKPath();
        switch (k)
        {
            case ShapeKind.RoundRect: float rad = (float)(Math.Min(r.Width, r.Height) * Math.Clamp(corner, 0, 0.5)); p.AddRoundRect(r, rad, rad); break;
            case ShapeKind.Ellipse: p.AddOval(r); break;
            case ShapeKind.Triangle: p.MoveTo(r.MidX, r.Top); p.LineTo(r.Right, r.Bottom); p.LineTo(r.Left, r.Bottom); p.Close(); break;
            case ShapeKind.Diamond: p.MoveTo(r.MidX, r.Top); p.LineTo(r.Right, r.MidY); p.LineTo(r.MidX, r.Bottom); p.LineTo(r.Left, r.MidY); p.Close(); break;
            case ShapeKind.Chevron:
                float n = r.Height / 2;
                p.MoveTo(r.Left, r.Top); p.LineTo(r.Right - n, r.Top); p.LineTo(r.Right, r.MidY); p.LineTo(r.Right - n, r.Bottom); p.LineTo(r.Left, r.Bottom); p.LineTo(r.Left + n, r.MidY); p.Close(); break;
            case ShapeKind.Pentagon:
                float q = r.Height / 2;
                p.MoveTo(r.Left, r.Top); p.LineTo(r.Right - q, r.Top); p.LineTo(r.Right, r.MidY); p.LineTo(r.Right - q, r.Bottom); p.LineTo(r.Left, r.Bottom); p.Close(); break;
            case ShapeKind.RightArrow:
                float hh = r.Height * 0.25f, head = Math.Min(r.Width * 0.4f, r.Height);
                p.MoveTo(r.Left, r.Top + hh); p.LineTo(r.Right - head, r.Top + hh); p.LineTo(r.Right - head, r.Top); p.LineTo(r.Right, r.MidY); p.LineTo(r.Right - head, r.Bottom); p.LineTo(r.Right - head, r.Bottom - hh); p.LineTo(r.Left, r.Bottom - hh); p.Close(); break;
            case ShapeKind.Hexagon:
                float h4 = r.Width / 4;
                p.MoveTo(r.Left + h4, r.Top); p.LineTo(r.Right - h4, r.Top); p.LineTo(r.Right, r.MidY); p.LineTo(r.Right - h4, r.Bottom); p.LineTo(r.Left + h4, r.Bottom); p.LineTo(r.Left, r.MidY); p.Close(); break;
            case ShapeKind.Line: p.MoveTo(r.Left, r.Top); p.LineTo(r.Right, r.Bottom); break;
            default: p.AddRect(r); break;
        }
        return p;
    }

    private static void DrawShape(SKCanvas c, ShapeElement s, SKRect r)
    {
        using var path = ShapePath(s.Kind, r, s.Corner);
        if (s.Shadow && s.Fill != null)
        {
            using var sp = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 40), ImageFilter = SKImageFilter.CreateBlur(10, 10) };
            c.Save(); c.Translate(0, 4); c.DrawPath(path, sp); c.Restore();
        }
        DrawFill(c, r, s.Fill, path);
        if (s.Stroke is { } st && s.StrokeWidth > 0)
            using (var p = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)s.StrokeWidth, Color = C(st) }) c.DrawPath(path, p);
        if (s.Text != null) DrawText(c, s.Text, r);
    }

    public static void DrawText(SKCanvas c, TextBody t, SKRect r)
    {
        double ins = t.InsetPt;
        var inner = new SKRect(r.Left + (float)ins, r.Top + (float)ins, r.Right - (float)ins, r.Bottom - (float)ins);
        // Lay out first to support vertical anchoring.
        var lines = new List<(string text, float x, float size, SKTypeface face, SKColor color, string? bullet, float bulletX, SKColor bulletColor, TextAlignment align, float indent, float spaceBefore, float lineH)>();
        float total = 0;
        foreach (var p in t.Paragraphs)
        {
            var run = p.Runs.FirstOrDefault() ?? new Run("");
            double size = run.Size ?? t.Size;
            bool bold = t.Bold || run.Bold, italic = t.Italic || run.Italic;
            var face = TextMeasurer.Face(run.Font ?? t.Font, bold, italic);
            float indent = (float)((p.Bullet != null ? t.Size * 0.9 : 0) + p.Level * t.Size * 1.4);
            var text = t.AllCaps ? p.Text.ToUpperInvariant() : p.Text;
            var wrapped = TextMeasurer.Wrap(text, run.Font ?? t.Font, size, inner.Width - indent, bold, italic, t.LetterSpacing);
            float lh = (float)(size * 1.2 * p.LineSpacing);
            total += (float)p.SpaceBeforePt;
            for (int i = 0; i < wrapped.Count; i++)
                lines.Add((wrapped[i], 0, (float)size, face, C(run.Color ?? t.Color), i == 0 ? p.Bullet : null, (float)(p.Level * t.Size * 1.4), C(p.BulletColor ?? run.Color ?? t.Color), p.Align, indent, i == 0 ? (float)p.SpaceBeforePt : 0, lh));
            total += lh * wrapped.Count + (float)p.SpaceAfterPt;
            if (lines.Count > 0) lines[^1] = lines[^1] with { spaceBefore = lines[^1].spaceBefore };
            lines.Add(("\u0000", 0, 0, face, default, null, 0, default, TextAlignment.Left, 0, 0, (float)p.SpaceAfterPt)); // paragraph spacer
        }
        float y = t.Anchor switch { TextAnchor.Middle => inner.MidY - total / 2, TextAnchor.Bottom => inner.Bottom - total, _ => inner.Top };
        foreach (var l in lines)
        {
            if (l.text == "\u0000") { y += l.lineH; continue; }
            y += l.spaceBefore;
            using var font = new SKFont(l.face, l.size);
            using var paint = new SKPaint { IsAntialias = true, Color = l.color };
            float baseline = y + l.size * 0.95f;
            float width = font.MeasureText(l.text) + (float)(t.LetterSpacing * Math.Max(0, l.text.Length - 1));
            float x = l.align switch
            {
                TextAlignment.Center => inner.Left + l.indent + (inner.Width - l.indent - width) / 2,
                TextAlignment.Right => inner.Right - width,
                _ => inner.Left + l.indent,
            };
            if (l.bullet != null)
                using (var bp = new SKPaint { IsAntialias = true, Color = l.bulletColor }) c.DrawText(l.bullet, inner.Left + l.bulletX, baseline, font, bp);
            if (Math.Abs(t.LetterSpacing) > 0.01)
            {
                float cx = x;
                foreach (var ch in l.text) { var st = ch.ToString(); c.DrawText(st, cx, baseline, font, paint); cx += font.MeasureText(st) + (float)t.LetterSpacing; }
            }
            else c.DrawText(l.text, x, baseline, font, paint);
            y += l.lineH;
        }
    }

    private static void DrawImage(SKCanvas c, ImageElement im, SKRect r)
    {
        using var bmp = SKBitmap.Decode(im.Data);
        if (bmp == null) return;
        var (cl, ct, cr, cb) = im.Crop;
        var src = SKRect.Create((float)(cl * bmp.Width), (float)(ct * bmp.Height), (float)((1 - cl - cr) * bmp.Width), (float)((1 - ct - cb) * bmp.Height));
        c.Save();
        using (var clip = new SKPath())
        {
            if (im.Shape == ImageShape.Ellipse) clip.AddOval(r);
            else if (im.Shape == ImageShape.RoundRect) clip.AddRoundRect(r, Math.Min(r.Width, r.Height) * 0.08f, Math.Min(r.Width, r.Height) * 0.08f);
            else clip.AddRect(r);
            c.ClipPath(clip, antialias: true);
        }
        using (var p = new SKPaint { IsAntialias = true }) c.DrawBitmap(bmp, src, r, p);
        c.Restore();
        if (im.Border is { } b) using (var p = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 3, Color = C(b), IsAntialias = true }) c.DrawRect(r, p);
    }

    private static void DrawTable(SKCanvas c, TableElement t, SKRect r)
    {
        int rows = Math.Max(1, t.Rows.Count), cols = Math.Max(1, t.Rows.Count == 0 ? 1 : t.Rows.Max(x => x.Count));
        float rh = r.Height / rows, cw = r.Width / cols;
        for (int i = 0; i < t.Rows.Count; i++)
            for (int j = 0; j < cols; j++)
            {
                var cell = SKRect.Create(r.Left + j * cw, r.Top + i * rh, cw, rh);
                var fill = i == 0 ? t.HeaderFill : i % 2 == 0 ? t.BandFill : t.BodyFill;
                using (var p = new SKPaint { Color = C(fill) }) c.DrawRect(cell, p);
                using (var p = new SKPaint { Color = C(t.Border), Style = SKPaintStyle.Stroke, StrokeWidth = 0.75f }) c.DrawRect(cell, p);
                var text = j < t.Rows[i].Count ? t.Rows[i][j] : "";
                DrawText(c, new TextBody { Paragraphs = { TextParagraph.Of(text) with { SpaceAfterPt = 0 } }, Font = t.Font, Size = t.Size, Bold = i == 0, Color = i == 0 ? t.HeaderText : t.BodyText, Anchor = TextAnchor.Middle, InsetPt = 6 }, cell);
            }
    }

    private static void DrawChart(SKCanvas c, ChartElement ch, SKRect r)
    {
        var colors = ch.Colors.Count > 0 ? ch.Colors : new List<Rgb> { Rgb.Parse("2563EB") };
        using var font = new SKFont(TextMeasurer.Face(ch.Font), (float)ch.FontSize);
        using var tp = new SKPaint { IsAntialias = true, Color = C(ch.TextColor) };
        if (ch.Kind is ChartKind.Pie or ChartKind.Doughnut)
        {
            var vals = ch.Series.FirstOrDefault()?.Values ?? new();
            double sum = Math.Max(1e-9, vals.Sum());
            float d = Math.Min(r.Width * 0.6f, r.Height - 10);
            var pr = SKRect.Create(r.Left + 10, r.MidY - d / 2, d, d);
            float start = -90;
            for (int i = 0; i < vals.Count; i++)
            {
                float sweep = (float)(vals[i] / sum * 360);
                using var p = new SKPaint { IsAntialias = true, Color = C(colors[i % colors.Count]) };
                c.DrawArc(pr, start, sweep, true, p);
                start += sweep;
                c.DrawRect(SKRect.Create(pr.Right + 20, pr.Top + 10 + i * 24, 12, 12), p);
                c.DrawText($"{(i < ch.Categories.Count ? ch.Categories[i] : "")} ({vals[i] / sum:P0})", pr.Right + 38, pr.Top + 21 + i * 24, font, tp);
            }
            if (ch.Kind == ChartKind.Doughnut) using (var hole = new SKPaint { IsAntialias = true, Color = SKColors.White, BlendMode = SKBlendMode.DstOut }) c.DrawOval(pr.MidX, pr.MidY, d * 0.29f, d * 0.29f, hole);
            return;
        }
        var all = ch.Series.SelectMany(s => s.Values).DefaultIfEmpty(0).ToList();
        double max = Math.Max(all.Max(), 0) * 1.12, min = Math.Min(all.Min(), 0);
        if (max - min < 1e-9) max = min + 1;
        var plot = new SKRect(r.Left + 40, r.Top + 10, r.Right - 10, r.Bottom - 28);
        using (var gp = new SKPaint { Color = C(ch.TextColor, 0.12), StrokeWidth = 0.75f })
            for (int g = 0; g <= 4; g++) { float gy = plot.Bottom - plot.Height * g / 4; c.DrawLine(plot.Left, gy, plot.Right, gy, gp); c.DrawText(((min + (max - min) * g / 4)).ToString("0.#"), r.Left, gy + 4, font, tp); }
        int n = Math.Max(1, ch.Categories.Count), sc = Math.Max(1, ch.Series.Count);
        float slot = plot.Width / n;
        for (int i = 0; i < n; i++) c.DrawText(ch.Categories[i], plot.Left + slot * i + slot / 2 - font.MeasureText(ch.Categories[i]) / 2, r.Bottom - 8, font, tp);
        for (int s = 0; s < ch.Series.Count; s++)
        {
            using var p = new SKPaint { IsAntialias = true, Color = C(colors[s % colors.Count]), StrokeWidth = 2.5f, Style = ch.Kind == ChartKind.Line ? SKPaintStyle.Stroke : SKPaintStyle.Fill };
            SKPoint? prev = null;
            for (int i = 0; i < Math.Min(n, ch.Series[s].Values.Count); i++)
            {
                double v = ch.Series[s].Values[i];
                float vy = plot.Bottom - (float)((v - min) / (max - min) * plot.Height);
                if (ch.Kind == ChartKind.Line)
                {
                    var pt = new SKPoint(plot.Left + slot * i + slot / 2, vy);
                    if (prev != null) c.DrawLine(prev.Value, pt, p);
                    using (var dot = new SKPaint { IsAntialias = true, Color = p.Color }) c.DrawCircle(pt, 4, dot);
                    prev = pt;
                }
                else
                {
                    float bw = slot * 0.7f / sc, bx = plot.Left + slot * i + slot * 0.15f + bw * s;
                    c.DrawRect(new SKRect(bx, vy, bx + bw - 2, plot.Bottom - (float)((0 - min) / (max - min) * plot.Height)), p);
                }
                if (ch.ShowValues) c.DrawText(v.ToString("0.##"), plot.Left + slot * i + slot / 2 - 8, vy - 4, font, tp);
            }
        }
    }
}

public enum IssueSeverity { Info, Warning, Error }
public sealed record DeckIssue(int Slide, IssueSeverity Severity, string Message);

/// <summary>
/// Checks a deck before export: text overflow and clipped titles (measured with the real fonts), minimum font
/// sizes, colour contrast (WCAG), distorted images, missing fonts, notes when requested, and PresentationML
/// schema validity of the written file.
/// </summary>
public static class DeckValidator
{
    public static List<DeckIssue> Validate(IReadOnlyList<SlideScene> slides, bool notesRequested)
    {
        var issues = new List<DeckIssue>();
        var fonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < slides.Count; i++)
        {
            var s = slides[i];
            int n = i + 1;
            var bg = s.Background.Color;
            foreach (var e in s.Elements)
            {
                if (e is ShapeElement { Text: { } t } sh && t.Role != "decor")
                {
                    fonts.Add(t.Font);
                    var needed = TextMeasurer.Height(t, sh.W, out var widest);
                    bool hasText = t.Paragraphs.Any(p => p.Text.Trim().Length > 0);
                    if (hasText && needed > sh.H + 2)
                        issues.Add(new DeckIssue(n, t.Role == "title" ? IssueSeverity.Error : IssueSeverity.Warning,
                            $"{(t.Role == "title" ? "Title" : "Text")} in “{sh.Name}” needs {needed:0} pt but has {sh.H:0} pt — shorten it or split the slide."));
                    if (hasText && widest > sh.W + 1) issues.Add(new DeckIssue(n, IssueSeverity.Warning, $"A word in “{sh.Name}” is wider than its box."));
                    double minSize = t.Paragraphs.Select(p => p.Runs.FirstOrDefault()?.Size ?? t.Size).DefaultIfEmpty(t.Size).Min();
                    if (hasText && minSize < 12 && sh.Name != "Footer") issues.Add(new DeckIssue(n, IssueSeverity.Warning, $"Text in “{sh.Name}” is {minSize:0} pt; presentation text should be at least 14 pt."));
                    var under = sh.Fill?.Opacity >= 0.95 ? sh.Fill.Color : BackgroundUnder(s, sh) ?? bg;
                    if (hasText && sh.Name != "Footer")
                    {
                        double cr = Rgb.Contrast(t.Color, under);
                        double need = t.Size >= 24 || t.Bold && t.Size >= 18.5 ? 3 : 4.5;
                        if (cr < need && !OnImage(s, sh)) issues.Add(new DeckIssue(n, IssueSeverity.Warning, $"Low contrast ({cr:0.0}:1) for text in “{sh.Name}”."));
                    }
                    if (sh.X < -1 || sh.Y < -1 || sh.X + sh.W > s.Width + 1 || sh.Y + sh.H > s.Height + 1)
                        if (hasText) issues.Add(new DeckIssue(n, IssueSeverity.Error, $"“{sh.Name}” extends beyond the slide."));
                }
                if (e is ImageElement im && im.PixelWidth > 0 && im.PixelHeight > 0)
                {
                    var (l, tt, r, b) = im.Crop;
                    double shown = im.PixelWidth * (1 - l - r) / (im.PixelHeight * (1 - tt - b));
                    double frame = im.W / im.H;
                    if (Math.Abs(shown / frame - 1) > 0.03) issues.Add(new DeckIssue(n, IssueSeverity.Error, "An image would be distorted (aspect ratio mismatch)."));
                    if (im.PixelWidth < im.W * 1.0) issues.Add(new DeckIssue(n, IssueSeverity.Info, "An image is low resolution for its size and may look soft when projected."));
                }
                if (e is ChartElement ch && ch.Series.Any(se => se.Values.Count != ch.Categories.Count))
                    issues.Add(new DeckIssue(n, IssueSeverity.Warning, "A chart series has a different number of values than categories."));
            }
            if (notesRequested && string.IsNullOrWhiteSpace(s.Notes)) issues.Add(new DeckIssue(n, IssueSeverity.Warning, "Speaker notes were requested but this slide has none."));
        }
        foreach (var f in fonts.Where(f => !TextMeasurer.IsInstalled(f)))
            issues.Add(new DeckIssue(0, IssueSeverity.Info, $"The font “{f}” isn't installed on this PC; PowerPoint will substitute it on machines without it."));
        return issues;
    }

    private static Rgb? BackgroundUnder(SlideScene s, ShapeElement target)
    {
        Rgb? best = null;
        foreach (var e in s.Elements)
        {
            if (ReferenceEquals(e, target)) break;
            if (e is ShapeElement { Fill: { } f } sh && f.Opacity >= 0.9 && sh.X <= target.X + 1 && sh.Y <= target.Y + 1 && sh.X + sh.W >= target.X + target.W - 1 && sh.Y + sh.H >= target.Y + target.H - 1)
                best = f.Color;
        }
        return best;
    }

    private static bool OnImage(SlideScene s, ShapeElement t) => s.Elements.OfType<ImageElement>().Any(im => im.X <= t.X && im.Y <= t.Y && im.X + im.W >= t.X + t.W && im.Y + im.H >= t.Y + t.H);

    /// <summary>Schema validation of a written .pptx.</summary>
    public static List<string> ValidatePackage(string path)
    {
        using var pkg = DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(path, false);
        return new DocumentFormat.OpenXml.Validation.OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2016)
            .Validate(pkg).Take(20).Select(e => $"{e.Part?.Uri}: {e.Description}").ToList();
    }
}
