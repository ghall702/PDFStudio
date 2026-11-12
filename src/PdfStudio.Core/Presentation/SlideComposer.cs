namespace PdfStudio.Core.Presentation;

/// <summary>
/// Turns slide content + a design into a positioned scene. Each layout has its own composition (cards, timelines,
/// chevrons, big numbers, split panels…); text sizes are fitted with the real fonts, never below readable minimums
/// (body 14 pt, titles 24 pt) — if text still doesn't fit, the validator reports it.
/// </summary>
public sealed class SlideComposer
{
    public DesignSpec D { get; }
    public double W { get; }
    public double H { get; }
    public const double MinBody = 14, MinTitle = 24;
    private double M => D.Margin * (W / 960);

    public SlideComposer(DesignSpec design, double width = 960, double height = 540) { D = design; W = width; H = height; }

    public SlideScene Compose(SlideContent c, int slideNumber, int slideCount, bool showSourceRefs = false)
    {
        var s = new SlideScene { Width = W, Height = H, Notes = c.Notes, LayoutName = SlideLayouts.Describe(c.Layout), Title = c.Title };
        switch (c.Layout)
        {
            case SlideLayouts.Title: TitleSlide(s, c); break;
            case SlideLayouts.Section: SectionSlide(s, c, slideNumber); break;
            case SlideLayouts.Agenda: AgendaSlide(s, c); break;
            case SlideLayouts.TwoColumn: Columns(s, c, 2); break;
            case SlideLayouts.ThreeColumns: Columns(s, c, 3); break;
            case SlideLayouts.ImageLeft: ImageSplit(s, c, imageLeft: true); break;
            case SlideLayouts.ImageRight: ImageSplit(s, c, imageLeft: false); break;
            case SlideLayouts.FullImage: FullImage(s, c); break;
            case SlideLayouts.Quote: QuoteSlide(s, c); break;
            case SlideLayouts.Timeline: Timeline(s, c); break;
            case SlideLayouts.Process: Process(s, c); break;
            case SlideLayouts.Chart: ChartSlide(s, c); break;
            case SlideLayouts.Table: TableSlide(s, c); break;
            case SlideLayouts.Stats: Stats(s, c); break;
            case SlideLayouts.Comparison: Comparison(s, c); break;
            case SlideLayouts.Conclusion: Conclusion(s, c); break;
            case SlideLayouts.References: References(s, c); break;
            default: if (c.Image != null) ImageSplit(s, c, imageLeft: false); else BulletsSlide(s, c); break;
        }
        bool feature = c.Layout is SlideLayouts.Title or SlideLayouts.Section or SlideLayouts.Conclusion or SlideLayouts.FullImage;
        if (!feature) Footer(s, slideNumber, showSourceRefs ? c.SourcePages : null);
        return s;
    }

    // ------------------------------------------------------------------ shared pieces

    private void Background(SlideScene s, bool feature)
    {
        var bg = feature ? D.FeatureBackground : D.Background;
        s.Background = D.BackgroundStyle switch
        {
            BackgroundStyle.Gradient when feature => new Fill { Color = bg, GradientTo = bg.Mix(D.Secondary, 0.45), GradientAngle = 35 },
            BackgroundStyle.Tinted => Fill.Solid(bg.Mix(D.Primary, 0.03)),
            _ => Fill.Solid(bg),
        };
    }

    private void Decorate(SlideScene s, bool feature)
    {
        var col = feature ? D.FeatureText : D.Primary;
        switch (D.Decor)
        {
            case DecorStyle.Bars:
                s.Elements.Add(new ShapeElement { Name = "Accent bar", X = 0, Y = 0, W = 10, H = H, Fill = Fill.Solid(feature ? D.Accent : D.Primary) });
                break;
            case DecorStyle.Corners:
                s.Elements.Add(new ShapeElement { Name = "Corner", Kind = ShapeKind.Triangle, X = W - 170, Y = -60, W = 260, H = 220, Rotation = 180, Fill = Fill.Solid(D.Secondary, feature ? 0.35 : 0.12) });
                s.Elements.Add(new ShapeElement { Name = "Corner", Kind = ShapeKind.Triangle, X = W - 90, Y = -40, W = 150, H = 130, Rotation = 180, Fill = Fill.Solid(D.Accent, feature ? 0.5 : 0.18) });
                break;
            case DecorStyle.Blobs:
                s.Elements.Add(new ShapeElement { Name = "Shape", Kind = ShapeKind.Ellipse, X = W - 220, Y = -120, W = 340, H = 340, Fill = Fill.Solid(feature ? D.FeatureText : D.Secondary, feature ? 0.10 : 0.12) });
                s.Elements.Add(new ShapeElement { Name = "Shape", Kind = ShapeKind.Ellipse, X = -110, Y = H - 140, W = 240, H = 240, Fill = Fill.Solid(D.Accent, feature ? 0.25 : 0.18) });
                break;
            case DecorStyle.Dots:
                for (int r = 0; r < 3; r++) for (int k = 0; k < 4; k++)
                    s.Elements.Add(new ShapeElement { Name = "Dot", Kind = ShapeKind.Ellipse, X = W - M - 70 + k * 18, Y = 26 + r * 18, W = 7, H = 7, Fill = Fill.Solid(feature ? D.FeatureText : D.Accent, 0.6) });
                break;
            case DecorStyle.Grid:
                for (int k = 0; k < 4; k++)
                    s.Elements.Add(new ShapeElement { Name = "Block", X = W - M - 4 * 16 + k * 16, Y = 30, W = 12, H = 12, Fill = Fill.Solid(D.Palette[k % D.Palette.Count]) });
                break;
            case DecorStyle.Frame:
                s.Elements.Add(new ShapeElement { Name = "Frame", X = 16, Y = 16, W = W - 32, H = H - 32, Stroke = feature ? D.FeatureText : D.Primary.Mix(Rgb.White, 0.5), StrokeWidth = 1 });
                break;
        }
    }

    private TextBody Body(IEnumerable<TextParagraph> paras, double size, Rgb? color = null, string? font = null, TextAnchor anchor = TextAnchor.Top, bool bold = false, string role = "body")
        => new() { Paragraphs = paras.ToList(), Size = size, Color = color ?? D.Text, Font = font ?? D.BodyFont, Anchor = anchor, Bold = bold, InsetPt = 2, Role = role };

    private TextBody Heading(string text, double size, Rgb color, TextAlignment align = TextAlignment.Left, TextAnchor anchor = TextAnchor.Top)
        => new()
        {
            Paragraphs = { new TextParagraph { Runs = { new Run(text) }, Align = align, SpaceAfterPt = 0, LineSpacing = 0.95 } },
            Size = size, Color = color, Font = D.HeadingFont, Anchor = anchor, AllCaps = D.HeadingUppercase, LetterSpacing = D.HeadingLetterSpacing, InsetPt = 2, Role = "title",
        };

    private TextBody FitHeading(string text, double w, double h, double max, Rgb color, TextAlignment align = TextAlignment.Left, TextAnchor anchor = TextAnchor.Top)
    {
        var size = TextMeasurer.Fit(sz => Heading(text, sz, color, align, anchor), w, h, max, MinTitle);
        return Heading(text, size, color, align, anchor);
    }

    private IEnumerable<TextParagraph> BulletParas(IEnumerable<string> items, Rgb? bulletColor = null, double spaceAfter = 8)
        => items.Select(t => new TextParagraph { Runs = { new Run(t) }, Bullet = D.BulletChar, BulletColor = bulletColor ?? D.Primary, SpaceAfterPt = spaceAfter, LineSpacing = 1.05 });

    private TextBody FitBody(IEnumerable<TextParagraph> paras, double w, double h, double max, Rgb? color = null, TextAnchor anchor = TextAnchor.Top)
    {
        var list = paras.ToList();
        var size = TextMeasurer.Fit(sz => Body(list, sz, color, anchor: anchor), w, h, max, MinBody);
        return Body(list, size, color, anchor: anchor);
    }

    /// <summary>Standard content-slide title; returns the y where content can start.</summary>
    private double Title(SlideScene s, string title, double maxWidth = 0)
    {
        double w = maxWidth > 0 ? maxWidth : W - 2 * M - (D.Decor is DecorStyle.Dots or DecorStyle.Grid ? 90 : 0);
        double top = M * 0.75;
        double x = M + (D.Decor == DecorStyle.Bars ? 6 : 0);
        var body = FitHeading(title, w, 92, D.HeadingSize, D.TitleStyle == TitleStyle.Banner ? D.Primary : D.Text);
        double hgt = Math.Min(92, TextMeasurer.Height(body, w, out _) + 4);
        s.Elements.Add(new ShapeElement { Name = "Title", X = x, Y = top, W = w, H = hgt, Text = body });
        double y = top + hgt + 8;
        if (D.Decor is DecorStyle.Lines or DecorStyle.Frame || D.TitleStyle == TitleStyle.Banner)
        {
            s.Elements.Add(new ShapeElement { Name = "Rule", X = x + 2, Y = y, W = 64, H = 4, Fill = Fill.Solid(D.Accent) });
            y += 14;
        }
        return y + 10;
    }

    private void Footer(SlideScene s, int n, IReadOnlyList<int>? pages)
    {
        var text = n.ToString();
        if (pages is { Count: > 0 }) text = $"Source: p. {Tools.PageRange.Format(pages.Select(p => p - 1))}    {n}";
        s.Elements.Add(new ShapeElement
        {
            Name = "Footer", X = W - M - 300, Y = H - 30, W = 300, H = 20,
            Text = Body(new[] { new TextParagraph { Runs = { new Run(text) }, Align = TextAlignment.Right, SpaceAfterPt = 0 } }, 10, D.MutedText),
        });
    }

    private void Picture(SlideScene s, SlideContent c, double x, double y, double w, double h, bool allowFullBleed = true)
    {
        if (c.Image == null || c.Image.Length == 0)
        {
            // Designed placeholder (replaceable in PowerPoint) so the layout still looks intentional.
            s.Elements.Add(new ShapeElement { Name = "Image placeholder", Kind = ShapeKind.RoundRect, Corner = D.Corner, X = x, Y = y, W = w, H = h, Fill = new Fill { Color = D.Primary.Mix(D.Background, 0.75), GradientTo = D.Secondary.Mix(D.Background, 0.7), GradientAngle = 45 } });
            return;
        }
        var shape = D.Images switch { ImageTreatment.Circle => ImageShape.Ellipse, ImageTreatment.Rounded => ImageShape.RoundRect, _ => ImageShape.Rect };
        if (shape == ImageShape.Ellipse) { double d = Math.Min(w, h); x += (w - d) / 2; y += (h - d) / 2; w = h = d; }
        s.Elements.Add(new ImageElement
        {
            Name = "Picture", X = x, Y = y, W = w, H = h, Data = c.Image, ContentType = c.Image[0] == 0xFF ? "image/jpeg" : "image/png",
            PixelWidth = c.ImagePixelWidth, PixelHeight = c.ImagePixelHeight, Crop = ImageElement.CoverCrop(c.ImagePixelWidth, c.ImagePixelHeight, w, h),
            Shape = shape, AltText = c.ImageIdea ?? c.Title, Border = D.Images == ImageTreatment.Framed ? D.Surface.Mix(D.Text, 0.15) : null,
        });
    }

    private ShapeElement Card(double x, double y, double w, double h, Rgb? fill = null) => new()
    {
        Name = "Card", Kind = D.Corner > 0.01 ? ShapeKind.RoundRect : ShapeKind.Rect, Corner = Math.Min(D.Corner, 0.25) * 0.6, X = x, Y = y, W = w, H = h,
        Fill = Fill.Solid(fill ?? D.Surface), Shadow = D.CardShadows, Stroke = D.CardShadows ? null : D.Surface.Mix(D.Text, 0.08), StrokeWidth = D.CardShadows ? 0 : 0.75,
    };

    // ------------------------------------------------------------------ layouts

    private void TitleSlide(SlideScene s, SlideContent c)
    {
        Background(s, feature: true);
        var fg = D.FeatureText;
        switch (D.TitleStyle)
        {
            case TitleStyle.Split:
                s.Background = Fill.Solid(D.Background);
                s.Elements.Add(new ShapeElement { Name = "Panel", X = 0, Y = 0, W = W * 0.55, H = H, Fill = new Fill { Color = D.Primary, GradientTo = D.Primary.Mix(D.Secondary, 0.6), GradientAngle = 60 } });
                Picture(s, c, W * 0.55 + 30, 60, W * 0.45 - 60, H - 120);
                s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = H * 0.28, W = W * 0.55 - 2 * M, H = H * 0.34, Text = FitHeading(c.Title, W * 0.55 - 2 * M, H * 0.34, D.TitleSize + 6, D.FeatureText, anchor: TextAnchor.Bottom) });
                if (!string.IsNullOrEmpty(c.Subtitle))
                    s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M, Y = H * 0.66, W = W * 0.55 - 2 * M, H = H * 0.2, Text = FitBody(new[] { TextParagraph.Of(c.Subtitle!) }, W * 0.55 - 2 * M, H * 0.2, 22, D.FeatureText.Mix(D.Primary, 0.15)) });
                return;
            case TitleStyle.Editorial when c.Image != null:
                FullImage(s, c, big: true);
                return;
            case TitleStyle.Centered:
                Decorate(s, true);
                s.Elements.Add(new ShapeElement { Name = "Title", X = M * 1.5, Y = H * 0.24, W = W - 3 * M, H = H * 0.34, Text = FitHeading(c.Title, W - 3 * M, H * 0.34, D.TitleSize + 8, fg, TextAlignment.Center, TextAnchor.Bottom) });
                s.Elements.Add(new ShapeElement { Name = "Rule", Kind = ShapeKind.RoundRect, Corner = 0.5, X = W / 2 - 40, Y = H * 0.61, W = 80, H = 6, Fill = Fill.Solid(D.Accent) });
                if (!string.IsNullOrEmpty(c.Subtitle))
                    s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M * 2, Y = H * 0.66, W = W - 4 * M, H = H * 0.2, Text = FitBody(new[] { TextParagraph.Of(c.Subtitle!, TextAlignment.Center) }, W - 4 * M, H * 0.2, 22, fg) });
                return;
            case TitleStyle.Banner:
                s.Background = Fill.Solid(D.Background);
                Picture(s, c, 0, 0, W, H * 0.58);
                if (c.Image == null) s.Elements.RemoveAt(s.Elements.Count - 1);
                s.Elements.Add(new ShapeElement { Name = "Banner", X = 0, Y = c.Image == null ? 0 : H * 0.58, W = W, H = c.Image == null ? H : H * 0.42, Fill = Fill.Solid(D.FeatureBackground) });
                s.Elements.Add(new ShapeElement { Name = "Accent", X = 0, Y = (c.Image == null ? H * 0.5 : H * 0.58) - 6, W = W * 0.3, H = 6, Fill = Fill.Solid(D.Accent) });
                double ty = c.Image == null ? H * 0.22 : H * 0.62;
                s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = ty, W = W - 2 * M, H = H * 0.2, Text = FitHeading(c.Title, W - 2 * M, H * 0.2, D.TitleSize, fg, anchor: TextAnchor.Bottom) });
                if (!string.IsNullOrEmpty(c.Subtitle))
                    s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M, Y = ty + H * 0.21, W = W - 2 * M, H = H * 0.13, Text = FitBody(new[] { TextParagraph.Of(c.Subtitle!) }, W - 2 * M, H * 0.13, 20, fg) });
                return;
            default:
                Decorate(s, true);
                double textW = c.Image != null ? W * 0.52 : W - 2 * M;
                if (c.Image != null) Picture(s, c, W * 0.56, M, W * 0.44 - M, H - 2 * M);
                s.Elements.Add(new ShapeElement { Name = "Accent", X = M, Y = H * 0.3 - 18, W = 56, H = 5, Fill = Fill.Solid(D.Accent) });
                s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = H * 0.3, W = textW - M * 0.5, H = H * 0.34, Text = FitHeading(c.Title, textW - M * 0.5, H * 0.34, D.TitleSize + 6, fg) });
                if (!string.IsNullOrEmpty(c.Subtitle))
                    s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M, Y = H * 0.66, W = textW - M * 0.5, H = H * 0.2, Text = FitBody(new[] { TextParagraph.Of(c.Subtitle!) }, textW - M * 0.5, H * 0.2, 22, fg.Mix(D.FeatureBackground, 0.2)) });
                return;
        }
    }

    private void SectionSlide(SlideScene s, SlideContent c, int n)
    {
        Background(s, feature: true);
        Decorate(s, true);
        s.Elements.Add(new ShapeElement { Name = "Number", X = M, Y = H * 0.18, W = 260, H = 110, Text = Heading(n.ToString("00"), 88, D.Accent) });
        s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = H * 0.42, W = W - 2 * M, H = H * 0.28, Text = FitHeading(c.Title, W - 2 * M, H * 0.28, D.TitleSize + 4, D.FeatureText) });
        if (!string.IsNullOrEmpty(c.Subtitle))
            s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M, Y = H * 0.72, W = W * 0.7, H = H * 0.16, Text = FitBody(new[] { TextParagraph.Of(c.Subtitle!) }, W * 0.7, H * 0.16, 20, D.FeatureText.Mix(D.FeatureBackground, 0.25)) });
    }

    private void BulletsSlide(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        double x = M + (D.Decor == DecorStyle.Bars ? 6 : 0), w = W - 2 * M, h = H - y - 50;
        if (c.Bullets.Count is >= 2 and <= 4 && c.Bullets.All(b => b.Length < 120))
        {
            // Few points: a grid of numbered cards reads better than a bullet list.
            int n = c.Bullets.Count, cols = n == 4 ? 2 : n;
            int rows = (n + cols - 1) / cols;
            double gap = 18, cw = (w - gap * (cols - 1)) / cols, ch = (h - gap * (rows - 1)) / rows;
            // Size cards to their content (at the body size) and centre the group in the free space.
            double need = c.Bullets.Max(b => TextMeasurer.Height(Body(new[] { TextParagraph.Of(b) }, D.BodySize + 2), cw - 36, out _));
            ch = Math.Min(ch, Math.Max(need + 96, 150));
            y += Math.Max(0, (h - (ch * rows + gap * (rows - 1))) / 2 - 10);
            for (int i = 0; i < n; i++)
            {
                double cx = x + (i % cols) * (cw + gap), cy = y + (i / cols) * (ch + gap);
                s.Elements.Add(Card(cx, cy, cw, ch));
                var color = D.Palette[i % D.Palette.Count];
                s.Elements.Add(new ShapeElement { Name = "Badge", Kind = ShapeKind.Ellipse, X = cx + 18, Y = cy + 18, W = 36, H = 36, Fill = Fill.Solid(color),
                    Text = Body(new[] { TextParagraph.Of((i + 1).ToString(), TextAlignment.Center) with { SpaceAfterPt = 0 } }, 16, ReadableOn(color), D.HeadingFont, TextAnchor.Middle, true) });
                s.Elements.Add(new ShapeElement { Name = "Point", X = cx + 18, Y = cy + 64, W = cw - 36, H = ch - 80, Text = FitBody(new[] { TextParagraph.Of(c.Bullets[i]) }, cw - 36, ch - 80, D.BodySize + 2) });
            }
            return;
        }
        s.Elements.Add(new ShapeElement { Name = "Content", X = x, Y = y, W = w, H = h, Text = FitBody(BulletParas(c.Bullets), w, h, D.BodySize + 2) });
    }

    private void AgendaSlide(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var items = c.Bullets.Count > 0 ? c.Bullets : c.Steps.Select(st => st.Title).ToList();
        int cols = items.Count > 5 ? 2 : 1;
        int perCol = (items.Count + cols - 1) / cols;
        double gap = 24, cw = (W - 2 * M - gap * (cols - 1)) / cols, rowH = Math.Min(64, (H - y - 50) / Math.Max(1, perCol));
        for (int i = 0; i < items.Count; i++)
        {
            double cx = M + (i / perCol) * (cw + gap), cy = y + (i % perCol) * rowH;
            s.Elements.Add(new ShapeElement { Name = "Number", Kind = ShapeKind.Ellipse, X = cx, Y = cy + rowH / 2 - 18, W = 36, H = 36, Fill = Fill.Solid(D.Primary),
                Text = Body(new[] { TextParagraph.Of((i + 1).ToString(), TextAlignment.Center) with { SpaceAfterPt = 0 } }, 15, ReadableOn(D.Primary), D.HeadingFont, TextAnchor.Middle, true) });
            s.Elements.Add(new ShapeElement { Name = "Item", X = cx + 50, Y = cy, W = cw - 54, H = rowH, Text = FitBody(new[] { TextParagraph.Of(items[i]) with { SpaceAfterPt = 0 } }, cw - 54, rowH, D.BodySize + 2, anchor: TextAnchor.Middle) });
        }
    }

    private void Columns(SlideScene s, SlideContent c, int n)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var cols = c.Columns.Take(n).ToList();
        while (cols.Count < n && c.Bullets.Count > cols.Count) cols.Add(new ColumnContent { Heading = c.Bullets[cols.Count] });
        n = Math.Max(1, cols.Count);
        double gap = 22, cw = (W - 2 * M - gap * (n - 1)) / n, ch = H - y - 50;
        for (int i = 0; i < cols.Count; i++)
        {
            double cx = M + i * (cw + gap);
            var color = D.Palette[i % D.Palette.Count];
            s.Elements.Add(Card(cx, y, cw, ch));
            s.Elements.Add(new ShapeElement { Name = "Accent", X = cx, Y = y, W = cw, H = 6, Fill = Fill.Solid(color) });
            var head = FitHeading(cols[i].Heading, cw - 40, 64, Math.Min(26, D.HeadingSize - 6), D.Text);
            s.Elements.Add(new ShapeElement { Name = "Heading", X = cx + 20, Y = y + 22, W = cw - 40, H = 64, Text = head });
            s.Elements.Add(new ShapeElement { Name = "Body", X = cx + 20, Y = y + 92, W = cw - 40, H = ch - 110, Text = FitBody(BulletParas(cols[i].Points, color, 6), cw - 40, ch - 110, D.BodySize) });
        }
    }

    private void ImageSplit(SlideScene s, SlideContent c, bool imageLeft)
    {
        Background(s, false); Decorate(s, false);
        bool bleed = D.Images == ImageTreatment.FullBleed;
        double imgW = W * 0.44;
        double ix = imageLeft ? (bleed ? 0 : M) : (bleed ? W - imgW : W - M - imgW + 10);
        double iy = bleed ? 0 : M * 0.75, ih = bleed ? H : H - M * 1.5;
        Picture(s, c, ix, iy, bleed ? imgW : imgW - 10, ih);
        double tx = imageLeft ? ix + imgW + 26 : M, tw = W - imgW - M - 26 - (bleed ? 0 : M) + (bleed ? -M : 10);
        double y = Title(s, c.Title, tw);
        if (imageLeft) foreach (var e in s.Elements.Where(e => e.Name is "Title" or "Rule").ToList()) { var i = s.Elements.IndexOf(e); s.Elements[i] = e with { X = e.X + tx - M }; }
        var items = c.Bullets.Count > 0 ? BulletParas(c.Bullets) : new[] { TextParagraph.Of(c.Subtitle ?? "") };
        s.Elements.Add(new ShapeElement { Name = "Content", X = tx, Y = y, W = tw, H = H - y - 50, Text = FitBody(items, tw, H - y - 50, D.BodySize + 2) });
    }

    private void FullImage(SlideScene s, SlideContent c, bool big = false)
    {
        s.Background = Fill.Solid(D.FeatureBackground);
        if (c.Image != null)
            s.Elements.Add(new ImageElement { Name = "Picture", X = 0, Y = 0, W = W, H = H, Data = c.Image, ContentType = c.Image[0] == 0xFF ? "image/jpeg" : "image/png", PixelWidth = c.ImagePixelWidth, PixelHeight = c.ImagePixelHeight, Crop = ImageElement.CoverCrop(c.ImagePixelWidth, c.ImagePixelHeight, W, H), AltText = c.ImageIdea });
        // Scrim for legibility.
        s.Elements.Add(new ShapeElement { Name = "Scrim", X = 0, Y = H * 0.38, W = W, H = H * 0.62, Fill = new Fill { Color = Rgb.Black, Opacity = 0.0, GradientTo = Rgb.Black, GradientToOpacity = 0.68, GradientAngle = 90 } });
        s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = H * (big ? 0.5 : 0.58), W = W - 2 * M, H = H * (big ? 0.26 : 0.2), Text = FitHeading(c.Title, W - 2 * M, H * (big ? 0.26 : 0.2), big ? D.TitleSize + 6 : D.HeadingSize + 6, Rgb.White, anchor: TextAnchor.Bottom) });
        var sub = c.Subtitle ?? (c.Bullets.Count > 0 ? string.Join(" · ", c.Bullets.Take(3)) : null);
        if (!string.IsNullOrEmpty(sub))
            s.Elements.Add(new ShapeElement { Name = "Subtitle", X = M, Y = H * (big ? 0.78 : 0.8), W = W * 0.75, H = H * 0.13, Text = FitBody(new[] { TextParagraph.Of(sub!) }, W * 0.75, H * 0.13, 20, Rgb.White) });
    }

    private void QuoteSlide(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        s.Elements.Add(new ShapeElement { Name = "Quote mark", X = M - 6, Y = H * 0.02, W = 170, H = 200, Text = Heading("“", 150, D.Accent) with { Font = "Georgia", AllCaps = false, Role = "decor" } });
        var quote = c.Quote ?? c.Title;
        var size = TextMeasurer.Fit(sz => new TextBody { Paragraphs = { TextParagraph.Of(quote) }, Font = D.HeadingFont, Size = sz, Italic = true, InsetPt = 2 }, W - 2.6 * M, H * 0.46, 36, 20);
        s.Elements.Add(new ShapeElement { Name = "Quote", X = M * 1.3, Y = H * 0.28, W = W - 2.6 * M, H = H * 0.46, Text = new TextBody { Paragraphs = { TextParagraph.Of(quote) }, Font = D.HeadingFont, Size = size, Italic = true, Color = D.Text, InsetPt = 2, Anchor = TextAnchor.Middle } });
        if (!string.IsNullOrEmpty(c.Attribution))
            s.Elements.Add(new ShapeElement { Name = "Attribution", X = M * 1.3, Y = H * 0.77, W = W - 2.6 * M, H = 40, Text = Body(new[] { TextParagraph.Of("— " + c.Attribution) }, 18, D.MutedText) });
    }

    private void Timeline(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var items = c.Steps.Take(6).ToList();
        if (items.Count == 0) items = c.Bullets.Take(6).Select((b, i) => new StepItem { Label = (i + 1).ToString(), Title = b }).ToList();
        int n = Math.Max(1, items.Count);
        double lineY = y + (H - y) * 0.36, slot = (W - 2 * M) / n;
        s.Elements.Add(new ShapeElement { Name = "Timeline", X = M, Y = lineY - 2, W = W - 2 * M, H = 4, Fill = Fill.Solid(D.Primary.Mix(D.Background, 0.55)) });
        for (int i = 0; i < items.Count; i++)
        {
            double cx = M + slot * i + slot / 2;
            var color = D.Palette[i % D.Palette.Count];
            s.Elements.Add(new ShapeElement { Name = "Label", X = cx - slot / 2 + 6, Y = lineY - 54, W = slot - 12, H = 36, Text = Body(new[] { TextParagraph.Of(items[i].Label, TextAlignment.Center) with { SpaceAfterPt = 0 } }, 16, Legible(color, D.Background), D.HeadingFont, TextAnchor.Bottom, true) });
            s.Elements.Add(new ShapeElement { Name = "Marker", Kind = ShapeKind.Ellipse, X = cx - 11, Y = lineY - 11, W = 22, H = 22, Fill = Fill.Solid(color), Stroke = D.Background, StrokeWidth = 3 });
            double th = H - lineY - 70;
            var paras = new List<TextParagraph> { new() { Runs = { new Run(items[i].Title, Bold: true) }, Align = TextAlignment.Center, SpaceAfterPt = 4 } };
            if (!string.IsNullOrEmpty(items[i].Text)) paras.Add(TextParagraph.Of(items[i].Text, TextAlignment.Center));
            s.Elements.Add(new ShapeElement { Name = "Event", X = cx - slot / 2 + 8, Y = lineY + 24, W = slot - 16, H = th, Text = FitBody(paras, slot - 16, th, 18) });
        }
    }

    private void Process(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var items = c.Steps.Take(5).ToList();
        if (items.Count == 0) items = c.Bullets.Take(5).Select((b, i) => new StepItem { Title = b }).ToList();
        int n = Math.Max(1, items.Count);
        double gap = 8, cw = (W - 2 * M - gap * (n - 1)) / n, chev = 74;
        double detailNeed = items.Max(it => TextMeasurer.Height(Body(new[] { TextParagraph.Of(it.Title + " " + it.Text) }, 18), cw - 8, out _)) + 30;
        y += Math.Max(0, (H - y - 50 - (chev + 30 + detailNeed)) / 2);
        for (int i = 0; i < items.Count; i++)
        {
            double cx = M + i * (cw + gap);
            var color = D.Palette[i % D.Palette.Count];
            s.Elements.Add(new ShapeElement { Name = "Step", Kind = i == 0 ? ShapeKind.Pentagon : ShapeKind.Chevron, X = cx, Y = y + 8, W = cw + (i < n - 1 ? 14 : 0), H = chev, Fill = Fill.Solid(color),
                Text = Body(new[] { TextParagraph.Of(string.IsNullOrEmpty(items[i].Label) ? $"Step {i + 1}" : items[i].Label, TextAlignment.Center) with { SpaceAfterPt = 0 } }, 19, ReadableOn(color), D.HeadingFont, TextAnchor.Middle, true) });
            var paras = new List<TextParagraph> { new() { Runs = { new Run(items[i].Title, Bold: true) }, SpaceAfterPt = 6 } };
            if (!string.IsNullOrEmpty(items[i].Text)) paras.Add(TextParagraph.Of(items[i].Text));
            double th = H - (y + chev + 30) - 50;
            s.Elements.Add(new ShapeElement { Name = "Detail", X = cx + 4, Y = y + chev + 30, W = cw - 8, H = th, Text = FitBody(paras, cw - 8, th, 18) });
        }
    }

    private void ChartSlide(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var ch = c.Chart ?? new ChartContent();
        bool side = !string.IsNullOrEmpty(ch.Takeaway) || c.Bullets.Count > 0;
        double cw = side ? (W - 2 * M) * 0.62 : W - 2 * M;
        s.Elements.Add(new ChartElement
        {
            Name = "Chart", X = M, Y = y, W = cw, H = H - y - 46, Kind = ch.Kind, Categories = ch.Categories, Series = ch.Series,
            Colors = D.Palette.ToList(), Font = D.BodyFont, TextColor = D.Text, FontSize = 13,
        });
        if (side)
        {
            double tx = M + cw + 24, tw = W - M - tx;
            s.Elements.Add(Card(tx, y, tw, H - y - 46, D.Surface));
            var paras = new List<TextParagraph>();
            if (!string.IsNullOrEmpty(ch.Takeaway)) paras.Add(new TextParagraph { Runs = { new Run(ch.Takeaway!, Bold: true, Color: Legible(D.Primary, D.Surface)) }, SpaceAfterPt = 10 });
            paras.AddRange(BulletParas(c.Bullets, null, 6));
            s.Elements.Add(new ShapeElement { Name = "Takeaway", X = tx + 18, Y = y + 18, W = tw - 36, H = H - y - 82, Text = FitBody(paras, tw - 36, H - y - 82, 20) });
        }
    }

    private void TableSlide(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var rows = c.Table.Take(9).Select(r => r.Take(6).ToList()).ToList();
        if (rows.Count == 0) rows = c.Bullets.Select(b => new List<string> { b }).ToList();
        double rowH = Math.Min(44, (H - y - 50) / Math.Max(1, rows.Count));
        double size = rows.Count > 7 || rows.Max(r => r.Count) > 4 ? 14 : 16;
        s.Elements.Add(new TableElement
        {
            Name = "Table", X = M, Y = y, W = W - 2 * M, H = rowH * rows.Count, Rows = rows, Font = D.BodyFont, Size = size,
            HeaderFill = D.Primary, HeaderText = ReadableOn(D.Primary), BodyFill = D.Background, BandFill = D.Surface, BodyText = D.Text, Border = D.Surface.Mix(D.Text, 0.12),
        });
    }

    private void Stats(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var stats = c.Stats.Take(4).ToList();
        int n = Math.Max(1, stats.Count);
        double gap = 20, cw = (W - 2 * M - gap * (n - 1)) / n, ch = Math.Min(220, H - y - 60);
        if (c.Bullets.Count == 0) y += Math.Max(0, (H - y - 50 - ch) / 2 - 10);
        for (int i = 0; i < stats.Count; i++)
        {
            double cx = M + i * (cw + gap);
            var color = D.Palette[i % D.Palette.Count];
            s.Elements.Add(Card(cx, y, cw, ch));
            var valueSize = TextMeasurer.Fit(sz => Heading(stats[i].Value, sz, color, TextAlignment.Center), cw - 24, ch * 0.45, 66, 28);
            s.Elements.Add(new ShapeElement { Name = "Value", X = cx + 12, Y = y + 18, W = cw - 24, H = ch * 0.45, Text = Heading(stats[i].Value, valueSize, Legible(color, D.Surface, large: true), TextAlignment.Center, TextAnchor.Middle) with { AllCaps = false } });
            s.Elements.Add(new ShapeElement { Name = "Label", X = cx + 16, Y = y + ch * 0.5 + 10, W = cw - 32, H = ch * 0.5 - 24, Text = FitBody(new[] { TextParagraph.Of(stats[i].Label, TextAlignment.Center) }, cw - 32, ch * 0.5 - 24, 18) });
        }
        if (c.Bullets.Count > 0)
            s.Elements.Add(new ShapeElement { Name = "Note", X = M, Y = y + ch + 16, W = W - 2 * M, H = H - y - ch - 56, Text = FitBody(new[] { TextParagraph.Of(string.Join(" ", c.Bullets)) }, W - 2 * M, Math.Max(24, H - y - ch - 56), 16, D.MutedText) });
    }

    private void Comparison(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var cols = c.Columns.Take(2).ToList();
        while (cols.Count < 2) cols.Add(new ColumnContent());
        double gap = 56, cw = (W - 2 * M - gap) / 2, ch = H - y - 50;
        for (int i = 0; i < 2; i++)
        {
            double cx = M + i * (cw + gap);
            var color = i == 0 ? D.Primary : D.Secondary;
            s.Elements.Add(Card(cx, y, cw, ch));
            s.Elements.Add(new ShapeElement { Name = "Header", Kind = D.Corner > 0.01 ? ShapeKind.RoundRect : ShapeKind.Rect, Corner = Math.Min(0.3, D.Corner * 2), X = cx, Y = y, W = cw, H = 54, Fill = Fill.Solid(color),
                Text = Body(new[] { TextParagraph.Of(cols[i].Heading, TextAlignment.Center) with { SpaceAfterPt = 0 } }, 20, ReadableOn(color), D.HeadingFont, TextAnchor.Middle, true) });
            s.Elements.Add(new ShapeElement { Name = "Points", X = cx + 22, Y = y + 72, W = cw - 44, H = ch - 90, Text = FitBody(BulletParas(cols[i].Points, color, 6), cw - 44, ch - 90, D.BodySize) });
        }
        s.Elements.Add(new ShapeElement { Name = "vs", Kind = ShapeKind.Ellipse, X = W / 2 - 24, Y = y + ch / 2 - 24, W = 48, H = 48, Fill = Fill.Solid(D.Accent),
            Text = Body(new[] { TextParagraph.Of("vs", TextAlignment.Center) with { SpaceAfterPt = 0 } }, 15, ReadableOn(D.Accent), D.HeadingFont, TextAnchor.Middle, true) });
    }

    private void Conclusion(SlideScene s, SlideContent c)
    {
        Background(s, true); Decorate(s, true);
        s.Elements.Add(new ShapeElement { Name = "Title", X = M, Y = M, W = W - 2 * M, H = 90, Text = FitHeading(c.Title, W - 2 * M, 90, D.HeadingSize + 6, D.FeatureText) });
        var items = c.Bullets.Take(4).ToList();
        double y = M + 110, rowH = Math.Min(80, (H - y - M) / Math.Max(1, items.Count));
        for (int i = 0; i < items.Count; i++)
        {
            s.Elements.Add(new ShapeElement { Name = "Tick", Kind = ShapeKind.Ellipse, X = M, Y = y + i * rowH + rowH / 2 - 16, W = 32, H = 32, Fill = Fill.Solid(D.Accent),
                Text = Body(new[] { TextParagraph.Of("✓", TextAlignment.Center) with { SpaceAfterPt = 0 } }, 15, ReadableOn(D.Accent), "Segoe UI Symbol", TextAnchor.Middle, true) });
            s.Elements.Add(new ShapeElement { Name = "Takeaway", X = M + 48, Y = y + i * rowH, W = W - 2 * M - 48, H = rowH, Text = FitBody(new[] { TextParagraph.Of(items[i]) with { SpaceAfterPt = 0 } }, W - 2 * M - 48, rowH, 24, D.FeatureText, TextAnchor.Middle) });
        }
    }

    private void References(SlideScene s, SlideContent c)
    {
        Background(s, false); Decorate(s, false);
        double y = Title(s, c.Title);
        var items = c.References.Count > 0 ? c.References : c.Bullets;
        s.Elements.Add(new ShapeElement { Name = "References", X = M, Y = y, W = W - 2 * M, H = H - y - 50, Text = FitBody(items.Select(r => new TextParagraph { Runs = { new Run(r) }, SpaceAfterPt = 6 }), W - 2 * M, H - y - 50, 16, D.MutedText) });
    }

    /// <summary>
    /// The colour itself if it meets WCAG contrast on <paramref name="bg"/> (4.5:1, or 3:1 for large text);
    /// otherwise the nearest darker/lighter shade that does.
    /// </summary>
    public static Rgb Legible(Rgb color, Rgb bg, bool large = false)
    {
        double need = large ? 3.0 : 4.5;
        var target = bg.Luminance > 0.4 ? Rgb.Black : Rgb.White;
        for (double t = 0; t <= 1.0; t += 0.05)
        {
            var c = color.Mix(target, t);
            if (Rgb.Contrast(c, bg) >= need) return c;
        }
        return target;
    }

    /// <summary>Black or white, whichever reads better on <paramref name="bg"/>.</summary>
    public static Rgb ReadableOn(Rgb bg) => Rgb.Contrast(bg, Rgb.White) >= Rgb.Contrast(bg, Rgb.Parse("111111")) ? Rgb.White : Rgb.Parse("111111");
}
