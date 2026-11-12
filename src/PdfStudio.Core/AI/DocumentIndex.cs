using System.Text;
using System.Text.RegularExpressions;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;

namespace PdfStudio.Core.AI;

public sealed record Chunk(int Index, int Page, string Text)
{
    public string Label => $"p. {Page + 1}";
}

/// <summary>
/// Local, offline index of a document's text: per page, chunked (~1,500 chars, sentence-aligned) with BM25 ranking.
/// Built at background priority; pages without a text layer are recorded so the UI can offer OCR first.
/// Nothing leaves the machine until the user starts an AI action.
/// </summary>
public sealed partial class DocumentIndex
{
    public IReadOnlyList<string> PageTexts { get; }
    public IReadOnlyList<Chunk> Chunks { get; }
    public IReadOnlyList<int> PagesWithoutText { get; }
    public long TotalChars => PageTexts.Sum(t => (long)t.Length);
    public long EstimatedTokens => ModelCatalog.EstimateTokens(string.Concat(PageTexts));

    private readonly List<Dictionary<string, int>> _tf;
    private readonly Dictionary<string, int> _df = new();
    private readonly double _avgLen;

    private DocumentIndex(List<string> pages)
    {
        PageTexts = pages;
        PagesWithoutText = pages.Select((t, i) => (t, i)).Where(x => x.t.Trim().Length < 20).Select(x => x.i).ToList();
        var chunks = new List<Chunk>();
        for (int p = 0; p < pages.Count; p++)
            foreach (var c in Split(pages[p], 1500)) chunks.Add(new Chunk(chunks.Count, p, c));
        Chunks = chunks;
        _tf = chunks.Select(c => Terms(c.Text).GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count())).ToList();
        foreach (var tf in _tf) foreach (var t in tf.Keys) _df[t] = _df.GetValueOrDefault(t) + 1;
        _avgLen = _tf.Count == 0 ? 1 : _tf.Average(d => d.Values.Sum());
    }

    public static DocumentIndex Build(PdfDocument doc, IProgress<double>? progress = null, CancellationToken ct = default,
        IReadOnlyDictionary<int, string>? ocrText = null)
    {
        var pages = new List<string>(doc.PageCount);
        for (int i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t = ocrText != null && ocrText.TryGetValue(i, out var o) ? o : doc.GetPageText(i, GatePriority.Background);
            pages.Add(Normalize(t));
            if (i % 20 == 0) { progress?.Report((i + 1.0) / doc.PageCount); doc.MaybeRecycle(Rendering.MemoryBudget.PdfiumRetainedBytes); }
        }
        return new DocumentIndex(pages);
    }

    public static DocumentIndex FromTexts(IEnumerable<string> pages) => new(pages.Select(Normalize).ToList());

    private static string Normalize(string t) => MultiSpace().Replace(t.Replace("\r", "").Replace("\f", "\n"), " ").Trim();

    private static IEnumerable<string> Split(string text, int size)
    {
        if (text.Length <= size) { if (text.Length > 0) yield return text; yield break; }
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                int cut = text.LastIndexOfAny(new[] { '.', '\n', '!', '?' }, end - 1, Math.Min(end - start, 400));
                if (cut > start + size / 2) end = cut + 1;
            }
            yield return text[start..end].Trim();
            start = end;
        }
    }

    private static readonly HashSet<string> Stop = new("a an and are as at be by for from has have in is it its of on or that the this to was were will with which what who how why when where does do".Split(' '));

    private static IEnumerable<string> Terms(string s) => WordRx().Matches(s.ToLowerInvariant()).Select(m => Stem(m.Value)).Where(w => w.Length > 1 && !Stop.Contains(w));

    private static string Stem(string w) => w.Length > 5 && w.EndsWith("ing") ? w[..^3] : w.Length > 4 && w.EndsWith("es") ? w[..^2] : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w;

    /// <summary>Top chunks for a query (BM25), optionally restricted to pages.</summary>
    public List<(Chunk chunk, double score)> Search(string query, int k = 8, ISet<int>? pages = null)
    {
        var q = Terms(query).Distinct().ToList();
        int n = Chunks.Count;
        var scores = new List<(Chunk, double)>();
        for (int i = 0; i < n; i++)
        {
            if (pages != null && !pages.Contains(Chunks[i].Page)) continue;
            var tf = _tf[i];
            double len = tf.Values.Sum(), s = 0;
            foreach (var t in q)
            {
                if (!tf.TryGetValue(t, out var f)) continue;
                double idf = Math.Log(1 + (n - _df[t] + 0.5) / (_df[t] + 0.5));
                s += idf * f * 2.2 / (f + 1.2 * (0.25 + 0.75 * len / _avgLen));
            }
            // Explicit page references ("page 15") pull that page in.
            if (s > 0 || pages != null) scores.Add((Chunks[i], s));
        }
        foreach (Match m in PageRefRx().Matches(query))
            if (int.TryParse(m.Groups[1].Value, out var p) && p >= 1 && p <= PageTexts.Count)
                foreach (var c in Chunks.Where(c => c.Page == p - 1)) scores.Add((c, 100));
        return scores.GroupBy(s => s.Item1.Index).Select(g => g.OrderByDescending(x => x.Item2).First())
                     .OrderByDescending(s => s.Item2).Take(k).OrderBy(s => s.Item1.Index).ToList();
    }

    /// <summary>Formats chunks as delimited, page-labelled excerpts for a prompt.</summary>
    public static string FormatExcerpts(IEnumerable<Chunk> chunks)
    {
        var sb = new StringBuilder();
        foreach (var c in chunks) sb.Append($"<excerpt page=\"{c.Page + 1}\">\n{c.Text.Replace("</excerpt>", "</ excerpt>")}\n</excerpt>\n");
        return sb.ToString();
    }

    /// <summary>Groups pages into batches of at most <paramref name="maxChars"/> characters (for map-reduce over long documents).</summary>
    public List<(int firstPage, int lastPage, string text)> Batches(int maxChars, IReadOnlyCollection<int>? pages = null)
    {
        var result = new List<(int, int, string)>();
        var sb = new StringBuilder();
        int first = -1, last = -1;
        foreach (var p in (pages ?? Enumerable.Range(0, PageTexts.Count).ToList()).OrderBy(x => x))
        {
            var block = $"<page number=\"{p + 1}\">\n{PageTexts[p]}\n</page>\n";
            if (sb.Length > 0 && sb.Length + block.Length > maxChars) { result.Add((first, last, sb.ToString())); sb.Clear(); first = -1; }
            if (first < 0) first = p;
            last = p;
            if (block.Length > maxChars) block = block[..maxChars]; // a single enormous page is truncated, and reported by the caller
            sb.Append(block);
        }
        if (sb.Length > 0) result.Add((first, last, sb.ToString()));
        return result;
    }

    [GeneratedRegex(@"[ \t]+")] private static partial Regex MultiSpace();
    [GeneratedRegex(@"[\p{L}\p{N}]+")] private static partial Regex WordRx();
    [GeneratedRegex(@"\bpages?\s+(\d{1,5})", RegexOptions.IgnoreCase)] private static partial Regex PageRefRx();
}
