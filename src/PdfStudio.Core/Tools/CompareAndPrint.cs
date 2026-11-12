using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;

namespace PdfStudio.Core.Tools;

public enum DiffKind { Same, Inserted, Deleted }
public sealed record DiffToken(string Text, DiffKind Kind);
public sealed record PageComparison(int PageA, int PageB, IReadOnlyList<DiffToken> Tokens, double VisualDifference)
{
    public int Changes => Tokens.Count(t => t.Kind != DiffKind.Same);
}

/// <summary>Word-level text comparison (Myers/LCS) plus a coarse visual difference score per page pair.</summary>
public static class PdfCompare
{
    public static List<PageComparison> Compare(PdfDocument a, PdfDocument b, IProgress<ExportProgress>? progress = null, CancellationToken ct = default)
    {
        var result = new List<PageComparison>();
        int n = Math.Max(a.PageCount, b.PageCount);
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ta = i < a.PageCount ? a.GetPageText(i) : "";
            var tb = i < b.PageCount ? b.GetPageText(i) : "";
            double visual = i < a.PageCount && i < b.PageCount ? VisualDiff(a, b, i, ct) : 1;
            result.Add(new PageComparison(i < a.PageCount ? i : -1, i < b.PageCount ? i : -1, DiffWords(ta, tb), visual));
            progress?.Report(new ExportProgress(i + 1, n, null));
        }
        return result;
    }

    /// <summary>Writes a comparison report: .docx (Word, with coloured insertions/deletions), .md or .txt.</summary>
    public static void WriteReport(IReadOnlyList<PageComparison> results, string nameA, string nameB, string path)
    {
        var changed = results.Where(r => r.Tokens.Any(t => t.Kind != DiffKind.Same) || r.VisualDifference > 0.01).ToList();
        var model = new Conversion.DocModel { Title = $"Comparison: {nameA} vs {nameB}" };
        var sec = new Conversion.DocSection();
        model.Sections.Add(sec);
        sec.Blocks.Add(new Conversion.ParagraphBlock(model.Title, 1));
        sec.Blocks.Add(new Conversion.ParagraphBlock($"Generated {DateTime.Now:g}. {results.Count} page(s) compared; {changed.Count} differ."));
        var summary = new Conversion.TableBlock();
        summary.Rows.Add(new() { "Page", "Words added", "Words removed", "Visual difference" });
        foreach (var r in changed)
            summary.Rows.Add(new() { PageLabel(r), r.Tokens.Where(t => t.Kind == DiffKind.Inserted).Sum(t => WordCount(t.Text)).ToString(), r.Tokens.Where(t => t.Kind == DiffKind.Deleted).Sum(t => WordCount(t.Text)).ToString(), $"{r.VisualDifference:P1}" });
        if (changed.Count > 0) sec.Blocks.Add(summary);
        foreach (var r in changed)
        {
            sec.Blocks.Add(new Conversion.ParagraphBlock("Page " + PageLabel(r), 2));
            if (r.PageA < 0) { sec.Blocks.Add(new Conversion.ParagraphBlock($"This page exists only in {nameB}.")); continue; }
            if (r.PageB < 0) { sec.Blocks.Add(new Conversion.ParagraphBlock($"This page exists only in {nameA}.")); continue; }
            var para = new Conversion.ParagraphBlock();
            foreach (var t in Context(r.Tokens))
                para.Spans.Add(new Conversion.TextSpan(t.Text + " ", Bold: t.Kind != DiffKind.Same, ColorHex: t.Kind switch { DiffKind.Inserted => "1E8E3E", DiffKind.Deleted => "C5221F", _ => null },
                    Italic: t.Kind == DiffKind.Deleted));
            if (para.Spans.Count > 0) sec.Blocks.Add(para);
            if (!r.Tokens.Any(t => t.Kind != DiffKind.Same)) sec.Blocks.Add(new Conversion.ParagraphBlock("The text is identical; the page's appearance differs (images, layout or graphics)."));
        }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".docx") { Conversion.DocxWriter.Write(model, path); return; }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# " + model.Title).AppendLine();
        foreach (var b in sec.Blocks.Skip(1))
        {
            switch (b)
            {
                case Conversion.ParagraphBlock pb when pb.HeadingLevel > 0: sb.AppendLine().AppendLine("## " + pb.Text).AppendLine(); break;
                case Conversion.ParagraphBlock pb when ext == ".md":
                    sb.AppendLine(string.Concat(pb.Spans.Select(sp => sp.ColorHex == "1E8E3E" ? $"**+{sp.Text.Trim()}** " : sp.ColorHex == "C5221F" ? $"~~{sp.Text.Trim()}~~ " : sp.Text))).AppendLine();
                    break;
                case Conversion.ParagraphBlock pb:
                    sb.AppendLine(string.Concat(pb.Spans.Select(sp => sp.ColorHex == "1E8E3E" ? $"[+{sp.Text.Trim()}] " : sp.ColorHex == "C5221F" ? $"[-{sp.Text.Trim()}] " : sp.Text))).AppendLine();
                    break;
                case Conversion.TableBlock tb:
                    foreach (var (row, i) in tb.Rows.Select((r, i) => (r, i)))
                    {
                        sb.AppendLine("| " + string.Join(" | ", row) + " |");
                        if (i == 0) sb.AppendLine("|" + string.Concat(row.Select(_ => " --- |")));
                    }
                    sb.AppendLine();
                    break;
            }
        }
        File.WriteAllText(path, sb.ToString());
    }

    private static string PageLabel(PageComparison r) => r.PageA >= 0 && r.PageB >= 0 && r.PageA == r.PageB ? (r.PageA + 1).ToString() : $"{(r.PageA >= 0 ? (r.PageA + 1).ToString() : "—")} → {(r.PageB >= 0 ? (r.PageB + 1).ToString() : "—")}";
    private static int WordCount(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Changed tokens with up to 8 words of unchanged context either side; long unchanged runs become “…”.</summary>
    private static IEnumerable<DiffToken> Context(IReadOnlyList<DiffToken> tokens)
    {
        var words = tokens.SelectMany(t => t.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => new DiffToken(w, t.Kind))).ToList();
        var keep = new bool[words.Count];
        for (int i = 0; i < words.Count; i++)
            if (words[i].Kind != DiffKind.Same)
                for (int k = Math.Max(0, i - 8); k <= Math.Min(words.Count - 1, i + 8); k++) keep[k] = true;
        bool gap = false;
        for (int i = 0; i < words.Count; i++)
        {
            if (keep[i]) { gap = false; yield return words[i]; }
            else if (!gap) { gap = true; yield return new DiffToken("…", DiffKind.Same); }
        }
    }

    public static List<DiffToken> DiffWords(string a, string b)
    {
        var x = a.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var y = b.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // LCS on words (pages are small enough; guard against pathological sizes).
        if ((long)x.Length * y.Length > 25_000_000) return new() { new(a, DiffKind.Deleted), new(b, DiffKind.Inserted) };
        var dp = new int[x.Length + 1, y.Length + 1];
        for (int i = x.Length - 1; i >= 0; i--)
            for (int j = y.Length - 1; j >= 0; j--)
                dp[i, j] = x[i] == y[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var tokens = new List<DiffToken>();
        int p = 0, q = 0;
        while (p < x.Length && q < y.Length)
        {
            if (x[p] == y[q]) { Add(tokens, x[p], DiffKind.Same); p++; q++; }
            else if (dp[p + 1, q] >= dp[p, q + 1]) Add(tokens, x[p++], DiffKind.Deleted);
            else Add(tokens, y[q++], DiffKind.Inserted);
        }
        while (p < x.Length) Add(tokens, x[p++], DiffKind.Deleted);
        while (q < y.Length) Add(tokens, y[q++], DiffKind.Inserted);
        return tokens;
    }

    private static void Add(List<DiffToken> t, string w, DiffKind k)
    {
        if (t.Count > 0 && t[^1].Kind == k) t[^1] = t[^1] with { Text = t[^1].Text + " " + w };
        else t.Add(new DiffToken(w, k));
    }

    private static unsafe double VisualDiff(PdfDocument a, PdfDocument b, int i, CancellationToken ct)
    {
        const int W = 120, H = 160;
        using var ba = a.Render(i, W, H, 0, 0, W, H, RenderOptions.Thumbnail, GatePriority.Background, ct);
        using var bb = b.Render(i, W, H, 0, 0, W, H, RenderOptions.Thumbnail, GatePriority.Background, ct);
        if (ba == null || bb == null) return 0;
        long diff = 0;
        byte* pa = (byte*)ba.Pointer, pb = (byte*)bb.Pointer;
        for (int k = 0; k < W * H * 4; k++) diff += Math.Abs(pa[k] - pb[k]);
        return diff / (W * H * 4 * 255.0);
    }
}

public enum PagesPerSheet { One = 1, Two = 2, Four = 4, Six = 6, Nine = 9, Sixteen = 16 }
public enum PrintScaling { FitToPrintableArea, ActualSize, ShrinkOversized, Custom }
public enum PrintSubset { All, Odd, Even }

public sealed record PrintPlanOptions
{
    public string Range { get; init; } = "";
    public PrintSubset Subset { get; init; } = PrintSubset.All;
    public bool Reverse { get; init; }
    public PagesPerSheet PerSheet { get; init; } = PagesPerSheet.One;
    public bool Booklet { get; init; }
}

/// <summary>A printed sheet side: the source pages placed on it (−1 = blank slot) in reading order.</summary>
public sealed record PrintSheet(int[] Pages, int Columns, int Rows);

/// <summary>Turns print options into sheets. Booklet uses saddle-stitch imposition (2-up, duplex short-edge).</summary>
public static class PrintPlanner
{
    public static List<PrintSheet> Plan(int pageCount, PrintPlanOptions o)
    {
        var pages = PageRange.Parse(o.Range, pageCount);
        if (o.Subset == PrintSubset.Odd) pages = pages.Where(p => p % 2 == 0).ToList();
        else if (o.Subset == PrintSubset.Even) pages = pages.Where(p => p % 2 == 1).ToList();
        if (o.Booklet) return Booklet(pages);
        if (o.Reverse) pages.Reverse();
        int per = (int)o.PerSheet;
        var (cols, rows) = per switch { 2 => (2, 1), 4 => (2, 2), 6 => (3, 2), 9 => (3, 3), 16 => (4, 4), _ => (1, 1) };
        var sheets = new List<PrintSheet>();
        for (int i = 0; i < pages.Count; i += per)
        {
            var slot = Enumerable.Range(0, per).Select(k => i + k < pages.Count ? pages[i + k] : -1).ToArray();
            sheets.Add(new PrintSheet(slot, cols, rows));
        }
        return sheets;
    }

    /// <summary>For n pages (padded to a multiple of 4): sheet sides [n,1], [2,n-1], [n-2,3], [4,n-3] …</summary>
    public static List<PrintSheet> Booklet(IReadOnlyList<int> pages)
    {
        int n = (pages.Count + 3) / 4 * 4;
        int P(int k) => k < pages.Count ? pages[k] : -1;
        var sheets = new List<PrintSheet>();
        for (int i = 0; i < n / 2; i += 2)
        {
            sheets.Add(new PrintSheet(new[] { P(n - 1 - i), P(i) }, 2, 1));
            sheets.Add(new PrintSheet(new[] { P(i + 1), P(n - 2 - i) }, 2, 1));
        }
        return sheets;
    }
}
