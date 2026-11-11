using PdfStudio.Core.Documents;

namespace PdfStudio.Core.Rendering;

public enum ViewMode { SinglePage, Continuous, TwoPage, TwoPageContinuous }

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IntersectsWith(RectD o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
    public RectD Intersect(RectD o)
    {
        double x = Math.Max(X, o.X), y = Math.Max(Y, o.Y), r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r <= x || b <= y ? default : new RectD(x, y, r - x, b - y);
    }
    public RectD Inflate(double dx, double dy) => new(X - dx, Y - dy, Width + 2 * dx, Height + 2 * dy);
    public bool Contains(double px, double py) => px >= X && px <= Right && py >= Y && py <= Bottom;
    public double CenterY => Y + Height / 2;
    public double CenterX => X + Width / 2;
}

/// <summary>
/// Positions pages for a view mode at a zoom (in device-independent pixels; 1 pt = zoom × 96/72 DIP).
/// O(n) to build, O(log n) to find visible pages, so it is rebuilt freely on zoom/resize even for thousands of pages.
/// </summary>
public sealed class PageLayout
{
    public const double DipPerPoint = 96.0 / 72.0;
    public RectD[] PageRects { get; }
    public double ExtentWidth { get; }
    public double ExtentHeight { get; }
    public ViewMode Mode { get; }
    public double Zoom { get; }
    /// <summary>SinglePage/TwoPage: the page (or spread's first page) being shown.</summary>
    public int AnchorPage { get; }
    private readonly int[] _rowStart; // for binary search: rows sorted by Y
    private readonly double[] _rowTop;

    public double Gap { get; }
    public double Margin { get; }

    private PageLayout(RectD[] rects, double w, double h, ViewMode mode, double zoom, int anchor, int[] rowStart, double[] rowTop, double gap, double margin)
    { PageRects = rects; ExtentWidth = w; ExtentHeight = h; Mode = mode; Zoom = zoom; AnchorPage = anchor; _rowStart = rowStart; _rowTop = rowTop; Gap = gap; Margin = margin; }

    public static PageLayout Build(IReadOnlyList<PageInfo> pages, ViewMode mode, double zoom, double viewportWidth,
        int anchorPage = 0, bool coverAlone = true, double gap = 14, double margin = 28)
    {
        int n = pages.Count;
        var rects = new RectD[n];
        for (int i = 0; i < n; i++) rects[i] = new RectD(0, 0, -1, -1); // hidden by default
        double s = zoom * DipPerPoint;
        var rowStarts = new List<int>();
        var rowTops = new List<double>();
        double y = margin, maxW = 0;

        IEnumerable<int[]> Rows()
        {
            bool two = mode is ViewMode.TwoPage or ViewMode.TwoPageContinuous;
            if (!two) { for (int i = 0; i < n; i++) yield return new[] { i }; yield break; }
            int start = 0;
            if (coverAlone && n > 0) { yield return new[] { 0 }; start = 1; }
            for (int i = start; i < n; i += 2) yield return i + 1 < n ? new[] { i, i + 1 } : new[] { i };
        }

        var rows = Rows().ToList();
        if (mode is ViewMode.SinglePage or ViewMode.TwoPage)
        {
            int ri = Math.Max(0, rows.FindIndex(r => r.Contains(anchorPage)));
            rows = rows.Count == 0 ? rows : new List<int[]> { rows[ri] };
        }
        foreach (var row in rows)
        {
            double rowW = row.Sum(i => pages[i].Width * s) + gap * (row.Length - 1);
            double rowH = row.Max(i => pages[i].Height * s);
            maxW = Math.Max(maxW, rowW);
            rowStarts.Add(row[0]); rowTops.Add(y);
            double x = 0;
            foreach (var i in row)
            {
                double w = pages[i].Width * s, h = pages[i].Height * s;
                rects[i] = new RectD(x, y + (rowH - h) / 2, w, h); // relative x; centred below
                x += w + gap;
            }
            y += rowH + gap;
        }
        double extentW = Math.Max(viewportWidth, maxW + 2 * margin);
        // Centre each row horizontally in the extent.
        foreach (var row in rows)
        {
            double rowW = row.Sum(i => rects[i].Width) + gap * (row.Length - 1);
            double off = (extentW - rowW) / 2;
            // Two-page cover page sits on the right like a book.
            if (row.Length == 1 && mode is ViewMode.TwoPage or ViewMode.TwoPageContinuous && row[0] == 0 && coverAlone && n > 1)
                off = (extentW - (rects[0].Width * 2 + gap)) / 2 + rects[0].Width + gap;
            foreach (var i in row) rects[i] = rects[i] with { X = rects[i].X + off };
        }
        double extentH = Math.Max(y - gap + margin, margin * 2);
        return new PageLayout(rects, extentW, extentH, mode, zoom, anchorPage, rowStarts.ToArray(), rowTops.ToArray(), gap, margin);
    }

    public bool IsShown(int i) => PageRects[i].Width > 0;

    /// <summary>Pages intersecting <paramref name="viewport"/>, in order.</summary>
    public IEnumerable<int> PagesIn(RectD viewport)
    {
        if (_rowTop.Length == 0) yield break;
        int lo = 0, hi = _rowTop.Length - 1, first = 0;
        while (lo <= hi) { int mid = (lo + hi) / 2; if (_rowTop[mid] <= viewport.Y) { first = mid; lo = mid + 1; } else hi = mid - 1; }
        for (int r = Math.Max(0, first - 1); r < _rowTop.Length; r++)
        {
            if (_rowTop[r] > viewport.Bottom) yield break;
            int end = r + 1 < _rowStart.Length ? _rowStart[r + 1] : PageRects.Length;
            for (int i = _rowStart[r]; i < end && i < PageRects.Length; i++)
                if (IsShown(i) && PageRects[i].IntersectsWith(viewport)) yield return i;
        }
    }

    /// <summary>The page whose area is most visible (for the page indicator).</summary>
    public int CurrentPage(RectD viewport)
    {
        int best = AnchorPage; double bestArea = -1;
        foreach (var i in PagesIn(viewport))
        {
            var a = PageRects[i].Intersect(viewport);
            double area = a.Width * a.Height;
            if (area > bestArea) { bestArea = area; best = i; }
        }
        return best;
    }

    /// <summary>Zoom so the widest page fills the viewport width.</summary>
    public static double FitWidthZoom(IReadOnlyList<PageInfo> pages, double viewportWidth, ViewMode mode, double margin = 28, double gap = 14)
    {
        if (pages.Count == 0) return 1;
        double w = pages.Max(p => p.Width);
        if (mode is ViewMode.TwoPage or ViewMode.TwoPageContinuous) w = w * 2 + gap / DipPerPoint;
        return Math.Max(0.05, (viewportWidth - margin * 2) / (w * DipPerPoint));
    }

    public static double FitPageZoom(IReadOnlyList<PageInfo> pages, int page, double viewportWidth, double viewportHeight, ViewMode mode, double margin = 28)
    {
        if (pages.Count == 0) return 1;
        var p = pages[Math.Clamp(page, 0, pages.Count - 1)];
        double w = p.Width * (mode is ViewMode.TwoPage or ViewMode.TwoPageContinuous ? 2 : 1);
        return Math.Max(0.05, Math.Min((viewportWidth - margin * 2) / (w * DipPerPoint), (viewportHeight - margin * 2) / (p.Height * DipPerPoint)));
    }
}

/// <summary>Where to draw one bitmap (cached or about to be rendered) in layout coordinates.</summary>
public readonly record struct TileDraw(RenderKey Key, RectD Dest);

public sealed class PageDraw
{
    public int PageIndex { get; init; }
    public RectD Rect { get; init; }
    public List<TileDraw> Tiles { get; } = new();
    /// <summary>Lower-resolution whole-page bitmap drawn underneath tiles (and while zooming).</summary>
    public RenderKey? Backing { get; set; }
}

public sealed class ViewportPlan
{
    public List<PageDraw> Pages { get; } = new();
    public List<(RenderKey key, RenderPriority priority, double order)> Requests { get; } = new();
}

/// <summary>
/// Decides what to draw and what to render for a viewport. Pure function of layout + viewport + zoom, so it is unit
/// tested and benchmarked without a UI.
/// </summary>
public static class ViewportPlanner
{
    /// <summary>Whole-page bitmaps up to this many pixels; beyond it (high zoom) only visible tiles are rendered.</summary>
    public const long MaxWholePagePixels = 6_000_000;
    public const int TileSize = 1024;

    /// <summary>
    /// Eighth-octave steps (≤ 9 % over-render, never under device resolution): small zoom changes reuse the same
    /// bitmaps (scaled) instead of re-rendering, without paying for a coarse step's extra pixels.
    /// </summary>
    public static double QuantizeScale(double s) => Math.Pow(2, Math.Ceiling(Math.Log2(Math.Max(s, 0.01)) * 8 - 0.05) / 8);

    public static ViewportPlan Plan(PdfDocument doc, long docId, IReadOnlyList<PageInfo> pages, PageLayout layout, RectD viewport,
        double devicePixelsPerDip, int renderFlags, double scrollVelocityDip = 0, double prefetchScreens = 1.25)
    {
        var plan = new ViewportPlan();
        double pointsToDevice = QuantizeScale(layout.Zoom * PageLayout.DipPerPoint * devicePixelsPerDip);
        double cx = viewport.CenterX, cy = viewport.CenterY;

        foreach (var i in layout.PagesIn(viewport))
        {
            var rect = layout.PageRects[i];
            var p = pages[i];
            var draw = new PageDraw { PageIndex = i, Rect = rect };
            int fw = Math.Max(1, (int)Math.Round(p.Width * pointsToDevice)), fh = Math.Max(1, (int)Math.Round(p.Height * pointsToDevice));
            double order = Math.Abs(rect.CenterY - cy) + Math.Abs(rect.CenterX - cx) * 0.25;
            if ((long)fw * fh <= MaxWholePagePixels)
            {
                var key = new RenderKey(docId, p.Key, p.Version, fw, fh, 0, 0, fw, fh, renderFlags);
                draw.Tiles.Add(new TileDraw(key, rect));
                plan.Requests.Add((key, RenderPriority.Visible, order));
            }
            else
            {
                // Low-res backing for the whole page, then crisp tiles for the visible part only.
                var backing = WholePageKeyWithin(docId, p, MaxWholePagePixels / 4, renderFlags);
                draw.Backing = backing;
                plan.Requests.Add((backing, RenderPriority.Visible, order - 1e6));
                var vis = rect.Intersect(viewport.Inflate(TileSize / devicePixelsPerDip * 0.5, TileSize / devicePixelsPerDip * 0.5));
                double sx = fw / rect.Width, sy = fh / rect.Height;
                int x0 = (int)((vis.X - rect.X) * sx) / TileSize, x1 = (int)Math.Ceiling((vis.Right - rect.X) * sx / TileSize);
                int y0 = (int)((vis.Y - rect.Y) * sy) / TileSize, y1 = (int)Math.Ceiling((vis.Bottom - rect.Y) * sy / TileSize);
                for (int ty = Math.Max(0, y0); ty < y1; ty++)
                for (int tx = Math.Max(0, x0); tx < x1; tx++)
                {
                    int px = tx * TileSize, py = ty * TileSize;
                    int w = Math.Min(TileSize, fw - px), h = Math.Min(TileSize, fh - py);
                    if (w <= 0 || h <= 0) continue;
                    var key = new RenderKey(docId, p.Key, p.Version, fw, fh, px, py, w, h, renderFlags);
                    var dest = new RectD(rect.X + px / sx, rect.Y + py / sy, w / sx, h / sy);
                    draw.Tiles.Add(new TileDraw(key, dest));
                    double tileOrder = Math.Abs(dest.CenterY - cy) + Math.Abs(dest.CenterX - cx);
                    plan.Requests.Add((key, dest.IntersectsWith(viewport) ? RenderPriority.Visible : RenderPriority.Prefetch, tileOrder));
                }
            }
            plan.Pages.Add(draw);
        }

        // Prefetch neighbours: more screens ahead in the scroll direction than behind.
        double ahead = viewport.Height * prefetchScreens, behind = viewport.Height * 0.5;
        var pre = scrollVelocityDip >= 0
            ? new RectD(viewport.X, viewport.Y - behind, viewport.Width, viewport.Height + ahead + behind)
            : new RectD(viewport.X, viewport.Y - ahead, viewport.Width, viewport.Height + ahead + behind);
        var visibleSet = plan.Pages.Select(d => d.PageIndex).ToHashSet();
        var candidates = layout.PagesIn(pre).ToList();
        // Always include the page after (and before) the visible ones, however tall the pages are.
        if (visibleSet.Count > 0)
        {
            int next = visibleSet.Max() + 1, prev = visibleSet.Min() - 1;
            if (next < pages.Count && layout.IsShown(next) && !candidates.Contains(next)) candidates.Add(next);
            if (prev >= 0 && layout.IsShown(prev) && !candidates.Contains(prev)) candidates.Add(prev);
        }
        foreach (var i in candidates)
        {
            if (visibleSet.Contains(i)) continue;
            var p = pages[i];
            var rect = layout.PageRects[i];
            int fw = Math.Max(1, (int)Math.Round(p.Width * pointsToDevice)), fh = Math.Max(1, (int)Math.Round(p.Height * pointsToDevice));
            var key = (long)fw * fh <= MaxWholePagePixels
                ? new RenderKey(docId, p.Key, p.Version, fw, fh, 0, 0, fw, fh, renderFlags)
                : WholePageKeyWithin(docId, p, MaxWholePagePixels / 4, renderFlags);
            plan.Requests.Add((key, RenderPriority.Prefetch, Math.Abs(rect.CenterY - cy)));
        }
        return plan;
    }

    public static RenderKey WholePageKeyWithin(long docId, PageInfo p, long maxPixels, int flags)
    {
        double s = Math.Sqrt(maxPixels / Math.Max(1.0, (double)p.Width * p.Height));
        int fw = Math.Max(1, (int)(p.Width * s)), fh = Math.Max(1, (int)(p.Height * s));
        return new RenderKey(docId, p.Key, p.Version, fw, fh, 0, 0, fw, fh, flags);
    }

    /// <summary>Thumbnail key: a fixed pixel width so the grid and the sidebar share bitmaps.</summary>
    public static RenderKey ThumbnailKey(long docId, PageInfo p, int pixelWidth, int flags = 1)
    {
        int fw = pixelWidth, fh = Math.Max(1, (int)Math.Round(pixelWidth * p.Height / Math.Max(1f, p.Width)));
        if (p.Height > p.Width * 1.0f && fh > pixelWidth * 1.5) { fh = (int)(pixelWidth * 1.5); fw = Math.Max(1, (int)Math.Round(fh * p.Width / p.Height)); }
        return new RenderKey(docId, p.Key, p.Version, fw, fh, 0, 0, fw, fh, flags | 0x10000);
    }
}
