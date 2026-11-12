using System.Text;
using System.Text.RegularExpressions;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;

namespace PdfStudio.Core.Conversion;

public sealed record MarkdownOptions
{
    public bool ExportImages { get; init; }
    /// <summary>Folder name (next to the .md file) for exported images.</summary>
    public string ImageFolderSuffix { get; init; } = "_images";
    public bool OcrScannedPages { get; init; } = true;
    public string OcrLanguage { get; init; } = "en";
    public bool PageBreakComments { get; init; }
}

/// <summary>
/// PDF → Markdown: headings, paragraphs, lists, tables and hyperlinks, from the same layout analysis as PDF → Word
/// (scanned pages go through OCR). Link annotations are re-attached to the words they cover; bare URLs become autolinks.
/// </summary>
public static partial class MarkdownExport
{
    public static async Task<string> ToMarkdownAsync(PdfDocument doc, IReadOnlyList<int> pages, string outputPath, MarkdownOptions o, IOcrEngine? ocr = null,
        IProgress<ConversionProgress>? progress = null, CancellationToken ct = default)
    {
        var md = new StringBuilder();
        string? imageDir = null;
        int imageNo = 0;
        for (int k = 0; k < pages.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pages[k];
            var model = await PdfConverter.ToDocModelAsync(doc, new[] { p }, new WordConversionOptions
            {
                Mode = WordLayoutMode.EditableFlow, IncludeImages = o.ExportImages, OcrScannedPages = o.OcrScannedPages, OcrLanguage = o.OcrLanguage,
            }, ocr, null, null, ct).ConfigureAwait(false);
            progress?.Report(new ConversionProgress(k + 1, pages.Count, "Writing Markdown"));
            var links = SafeLinks(doc, p);
            if (o.PageBreakComments) md.Append($"<!-- page {p + 1} -->\n\n");
            foreach (var block in model.AllBlocks)
            {
                switch (block)
                {
                    case ParagraphBlock para:
                        var text = Inline(para, links);
                        if (text.Trim().Length == 0) continue;
                        // Leaving a list: Markdown needs a blank line before the next block.
                        if (para.ListLevel < 0 && md.Length > 1 && md[^1] == '\n' && md[^2] != '\n') md.Append('\n');
                        if (para.HeadingLevel > 0) md.Append(new string('#', Math.Clamp(para.HeadingLevel, 1, 6))).Append(' ').Append(text.Trim()).Append("\n\n");
                        else if (para.ListLevel >= 0) md.Append(new string(' ', para.ListLevel * 2)).Append(para.Numbered ? "1. " : "- ").Append(StripBullet(text.Trim())).Append('\n');
                        else md.Append(text.Trim()).Append("\n\n");
                        break;
                    case TableBlock table when table.Rows.Count > 0:
                        md.Append(Table(table)).Append('\n');
                        break;
                    case ImageBlock img when o.ExportImages && img.Data.Length > 0:
                        imageDir ??= Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, Path.GetFileNameWithoutExtension(outputPath) + o.ImageFolderSuffix);
                        Directory.CreateDirectory(imageDir);
                        var ext = img.ContentType == "image/jpeg" ? ".jpg" : ".png";
                        var name = $"page{p + 1}-image{++imageNo}{ext}";
                        await File.WriteAllBytesAsync(Path.Combine(imageDir, name), img.Data, ct).ConfigureAwait(false);
                        md.Append($"![{Escape(img.AltText ?? $"Image {imageNo}")}]({Path.GetFileName(imageDir)}/{name})\n\n");
                        break;
                }
            }
            // Close a trailing list before the next page.
            if (md.Length > 0 && md[^1] == '\n' && (md.Length < 2 || md[^2] != '\n')) md.Append('\n');
        }
        var result = Regex.Replace(md.ToString(), @"\n{3,}", "\n\n").Trim() + "\n";
        await File.WriteAllTextAsync(outputPath, result, new UTF8Encoding(false), ct).ConfigureAwait(false);
        return result;
    }

    private static List<(string anchor, string url)> SafeLinks(PdfDocument doc, int page)
    {
        var list = new List<(string, string)>();
        try
        {
            foreach (var l in doc.GetLinks(page))
            {
                if (l.Uri == null) continue;
                var anchor = doc.GetTextInRect(page, l.Rect);
                if (anchor.Length > 0) list.Add((Regex.Replace(anchor, @"\s+", " "), l.Uri));
            }
        }
        catch { }
        return list;
    }

    private static string Inline(ParagraphBlock para, List<(string anchor, string url)> links)
    {
        var sb = new StringBuilder();
        foreach (var span in para.Spans)
        {
            var t = Escape(span.Text);
            if (span.Link != null) t = $"[{t}]({span.Link})";
            else if (para.HeadingLevel == 0 && span.Bold && t.Trim().Length > 0) t = Wrap(t, "**");
            else if (para.HeadingLevel == 0 && span.Italic && t.Trim().Length > 0) t = Wrap(t, "*");
            sb.Append(t);
        }
        var text = Regex.Replace(sb.ToString(), @"[ \t]+", " ");
        foreach (var (anchor, url) in links.OrderByDescending(l => l.anchor.Length))
        {
            var esc = Escape(anchor);
            int i = text.IndexOf(esc, StringComparison.Ordinal);
            if (i < 0 || IsInsideLink(text, i)) continue;
            var replacement = esc == url || anchor == url ? $"<{url}>" : $"[{esc}]({url})";
            text = text[..i] + replacement + text[(i + esc.Length)..];
        }
        // Bare URLs that aren't already links.
        text = BareUrl().Replace(text, m => IsInsideLink(text, m.Index) ? m.Value : $"<{m.Value.Replace("\\", "")}>");
        return text;
    }

    private static bool IsInsideLink(string text, int index)
    {
        int open = text.LastIndexOf('[', index), close = text.LastIndexOf(']', index);
        int angle = text.LastIndexOf('<', index), angleClose = text.LastIndexOf('>', index);
        int paren = text.LastIndexOf("](", index, StringComparison.Ordinal);
        return open > close || angle > angleClose || paren >= 0 && text.IndexOf(')', paren) >= index;
    }

    private static string Wrap(string t, string m)
    {
        var lead = t.Length - t.TrimStart().Length; var trail = t.Length - t.TrimEnd().Length;
        return t[..lead] + m + t.Trim() + m + t[(t.Length - trail)..];
    }

    private static string StripBullet(string s) => Regex.Replace(s, @"^([•·▪◦●○■□➢►\-\*–]|\d+[\.\)]|[a-z][\.\)])\s+", "");

    public static string Escape(string s) => Regex.Replace(s, @"([\\`*_\[\]#|])", @"\$1");

    private static string Table(TableBlock t)
    {
        int cols = t.Rows.Max(r => r.Count);
        string Row(List<string> r) => "| " + string.Join(" | ", Enumerable.Range(0, cols).Select(i => i < r.Count ? Escape(r[i].Replace("\n", " ").Trim()) : "")) + " |";
        var sb = new StringBuilder();
        sb.AppendLine(Row(t.Rows[0]));
        sb.AppendLine("|" + string.Concat(Enumerable.Repeat(" --- |", cols)));
        foreach (var r in t.Rows.Skip(1)) sb.AppendLine(Row(r));
        return sb.ToString();
    }

    [GeneratedRegex(@"(?<![<(\[])\bhttps?://[^\s<>)\]]+")] private static partial Regex BareUrl();
}
