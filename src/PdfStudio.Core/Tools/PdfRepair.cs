using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using SkiaSharp;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Tools;

public enum RepairOutcome { NoProblemsFound, Repaired, PartiallyRecovered, SalvagedContentOnly, Failed }

public sealed class RepairReport
{
    public RepairOutcome Outcome { get; set; }
    public long FileSize { get; set; }
    /// <summary>What was found when the file's structure was analysed.</summary>
    public List<string> Findings { get; } = new();
    /// <summary>What was done, in order.</summary>
    public List<string> Actions { get; } = new();
    /// <summary>What could not be recovered.</summary>
    public List<string> Losses { get; } = new();
    public int PagesInFile { get; set; }
    public int PagesRecovered { get; set; }
    public List<int> FailedPages { get; } = new();
    public int TextCharactersRecovered { get; set; }
    public int ImagesRecovered { get; set; }
    public string? OutputPath { get; set; }

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Outcome switch
        {
            RepairOutcome.NoProblemsFound => "No damage was found. A clean copy was saved.",
            RepairOutcome.Repaired => "The document was repaired. All pages were recovered.",
            RepairOutcome.PartiallyRecovered => $"The document was partly recovered: {PagesRecovered} of {PagesInFile} pages.",
            RepairOutcome.SalvagedContentOnly => "The document structure could not be rebuilt. Readable text and images were salvaged into a new PDF; the original layout is lost.",
            _ => "Nothing could be recovered from this file.",
        });
        if (Findings.Count > 0) { sb.AppendLine().AppendLine("Analysis:"); foreach (var f in Findings) sb.AppendLine("• " + f); }
        if (Actions.Count > 0) { sb.AppendLine().AppendLine("What was done:"); foreach (var a in Actions) sb.AppendLine("• " + a); }
        if (Losses.Count > 0) { sb.AppendLine().AppendLine("Could not be recovered:"); foreach (var l in Losses) sb.AppendLine("• " + l); }
        if (Outcome != RepairOutcome.Failed)
            sb.AppendLine().AppendLine($"Recovered: {PagesRecovered} page(s), {TextCharactersRecovered:N0} characters of text, {ImagesRecovered} image(s).");
        return sb.ToString();
    }
}

/// <summary>
/// Repairs damaged PDFs. Never writes to the input. Strategy, from least to most invasive:
/// 1. structural analysis (header, end marker, startxref, xref table);
/// 2. open with PDFium, which rebuilds a broken cross-reference table by scanning the objects;
///    if that fails, retry after removing junk before the header or appending a missing end marker;
/// 3. copy every page that still loads into a fresh document (a damaged page doesn't sink the others);
/// 4. if no structure can be opened at all, salvage: decode JPEG images and the text of content streams
///    straight from the bytes into a new, plainly laid out PDF.
/// </summary>
public static unsafe partial class PdfRepair
{
    public static RepairReport Repair(string inputPath, string outputPath, string? password = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (Path.GetFullPath(inputPath).Equals(Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The repaired file must be saved under a new name; the damaged original is never overwritten.");
        var rep = new RepairReport { FileSize = new FileInfo(inputPath).Length };
        progress?.Report("Analysing the file structure…");
        var analysis = Analyse(inputPath, rep);

        // Candidates to try opening, in order.
        var candidates = new List<(string label, Func<PdfDocument> open)>
        {
            ("the original file", () => PdfDocument.Open(inputPath, password)),
        };
        if (analysis.HeaderOffset > 0)
            candidates.Add(("the file with the junk before the PDF header removed", () => PdfDocument.OpenBytes(Slice(inputPath, analysis.HeaderOffset, analysis.MissingEof), password)));
        if (analysis.MissingEof)
            candidates.Add(("the file with a missing end-of-file marker added", () => PdfDocument.OpenBytes(Slice(inputPath, Math.Max(0, analysis.HeaderOffset), true), password)));

        foreach (var (label, open) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            PdfDocument? src = null;
            try { src = open(); }
            catch (PdfPasswordRequiredException) { throw; }
            catch (Exception ex) { rep.Actions.Add($"Opening {label} failed ({ex.Message})."); continue; }
            using (src)
            {
                rep.Actions.Add($"Opened {label}" + (analysis.StructureDamaged ? "; the cross-reference table was rebuilt by scanning the file's objects." : "."));
                progress?.Report("Recovering pages…");
                CopyLoadablePages(src, outputPath, rep, progress, ct);
            }
            if (rep.PagesRecovered == 0) { rep.Losses.Add("No page could be loaded."); continue; }
            rep.Outcome = rep.PagesRecovered < rep.PagesInFile ? RepairOutcome.PartiallyRecovered
                : rep.Findings.Count == 0 ? RepairOutcome.NoProblemsFound : RepairOutcome.Repaired;
            rep.OutputPath = outputPath;
            return rep;
        }

        progress?.Report("Salvaging text and images…");
        rep.Actions.Add("No usable document structure: salvaging content directly from the file's bytes.");
        Salvage(inputPath, outputPath, rep, ct);
        return rep;
    }

    // ------------------------------------------------------------------ analysis

    private sealed record Analysis(long HeaderOffset, bool MissingEof, bool StructureDamaged);

    private static Analysis Analyse(string path, RepairReport rep)
    {
        using var fs = File.OpenRead(path);
        var head = new byte[(int)Math.Min(4096, fs.Length)];
        fs.ReadExactly(head);
        long headerOffset = IndexOf(head, "%PDF-"u8);
        if (headerOffset < 0) rep.Findings.Add("The PDF header (%PDF-) is missing from the start of the file.");
        else if (headerOffset > 0) rep.Findings.Add($"There are {headerOffset} bytes of unrelated data before the PDF header.");
        int tailLen = (int)Math.Min(64 * 1024, fs.Length);
        var tail = new byte[tailLen];
        fs.Position = fs.Length - tailLen;
        fs.ReadExactly(tail);
        var tailText = Encoding.Latin1.GetString(tail);
        bool missingEof = !tailText.Contains("%%EOF");
        if (missingEof) rep.Findings.Add("The end-of-file marker is missing: the file is probably truncated (an interrupted download or copy).");
        bool damaged = missingEof;
        var m = StartXref().Matches(tailText);
        if (m.Count == 0) { rep.Findings.Add("The 'startxref' pointer to the cross-reference table is missing."); damaged = true; }
        else
        {
            long off = long.Parse(m[^1].Groups[1].Value) + Math.Max(0, headerOffset);
            if (off <= 0 || off >= fs.Length) { rep.Findings.Add("The cross-reference pointer points outside the file."); damaged = true; }
            else
            {
                fs.Position = off;
                var probe = new byte[32];
                int n = fs.Read(probe);
                var s = Encoding.Latin1.GetString(probe, 0, n).TrimStart();
                if (!s.StartsWith("xref") && !Regex.IsMatch(s, @"^\d+\s+\d+\s+obj"))
                { rep.Findings.Add("The cross-reference pointer doesn't point at a cross-reference table (malformed xref)."); damaged = true; }
            }
        }
        return new Analysis(Math.Max(0, headerOffset), missingEof, damaged || headerOffset != 0);
    }

    [GeneratedRegex(@"startxref\s+(\d+)")] private static partial Regex StartXref();

    private static long IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle);

    private static byte[] Slice(string path, long offset, bool appendEof)
    {
        var all = File.ReadAllBytes(path);
        var ms = new MemoryStream();
        ms.Write(all, (int)offset, all.Length - (int)offset);
        if (appendEof) ms.Write("\n%%EOF\n"u8);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ page recovery

    private static void CopyLoadablePages(PdfDocument src, string outputPath, RepairReport rep, IProgress<string>? progress, CancellationToken ct)
    {
        rep.PagesInFile = src.PageCount;
        using var dst = PdfDocument.CreateNew(Path.GetFileNameWithoutExtension(outputPath));
        for (int i = 0; i < src.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            bool ok;
            try
            {
                ok = src.WithPage(i, page => page != IntPtr.Zero, GatePriority.Background);
                if (ok) dst.InsertPagesFrom(src, new[] { i }, dst.PageCount, "Repair");
                // Verify the copy renders (forces every resource of the page to be parsed).
                if (ok) using (dst.RenderPage(dst.PageCount - 1, 0.1, RenderOptions.Thumbnail, GatePriority.Background, ct)) { }
            }
            catch (OperationCanceledException) { throw; }
            catch { ok = false; }
            if (!ok) { rep.FailedPages.Add(i + 1); continue; }
            rep.PagesRecovered++;
            try { rep.TextCharactersRecovered += src.GetPageText(i).Count(c => !char.IsWhiteSpace(c)); } catch { }
            try { rep.ImagesRecovered += Editing.ImageEditor.GetImages(src, i).Count; } catch { }
            if (i % 20 == 0) progress?.Report($"Recovering page {i + 1} of {src.PageCount}…");
        }
        if (rep.FailedPages.Count > 0) rep.Losses.Add($"Page(s) {PageRange.Format(rep.FailedPages.Select(p => p - 1))} were too damaged to load.");
        if (rep.PagesRecovered == 0) return;
        dst.Undo.ClearHistory();
        dst.Save(outputPath, new SaveOptions { BecomeDocumentPath = false });
        rep.Actions.Add($"Copied {rep.PagesRecovered} page(s) into a new, cleanly structured PDF.");
    }

    // ------------------------------------------------------------------ salvage

    private static void Salvage(string inputPath, string outputPath, RepairReport rep, CancellationToken ct)
    {
        var bytes = File.ReadAllBytes(inputPath);
        var images = new List<byte[]>();
        var text = new StringBuilder();
        foreach (var (start, end) in Streams(bytes))
        {
            ct.ThrowIfCancellationRequested();
            var data = bytes.AsSpan(start, end - start);
            if (data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                int eoi = data.LastIndexOf(new byte[] { 0xFF, 0xD9 });
                var jpg = (eoi > 0 ? data[..(eoi + 2)] : data).ToArray();
                using var codec = SKCodec.Create(new SKMemoryStream(jpg));
                if (codec != null && codec.Info.Width >= 16 && codec.Info.Height >= 16) images.Add(jpg);
                continue;
            }
            var content = TryInflate(data) ?? (LooksLikeContent(data) ? data.ToArray() : null);
            if (content == null) continue;
            var t = ExtractShownText(content);
            if (t.Length > 0) text.AppendLine(t);
        }
        var plain = text.ToString().Trim();
        rep.ImagesRecovered = images.Count;
        rep.TextCharactersRecovered = plain.Count(c => !char.IsWhiteSpace(c));
        if (images.Count == 0 && plain.Length == 0)
        {
            rep.Outcome = RepairOutcome.Failed;
            rep.Losses.Add("No readable text or images were found in the file.");
            return;
        }
        using var doc = PdfDocument.CreateNew(Path.GetFileNameWithoutExtension(outputPath));
        var opts = new ImagesToPdfOptions { Paper = PaperSize.A4, MarginPt = 36 };
        foreach (var img in images) ImagesToPdf.AppendImagePage(doc, img, opts);
        if (plain.Length > 0) TextPages.Append(doc, plain, "Recovered text");
        doc.Undo.ClearHistory();
        doc.Save(outputPath, new SaveOptions { BecomeDocumentPath = false });
        rep.PagesRecovered = doc.PageCount;
        rep.OutputPath = outputPath;
        rep.Outcome = RepairOutcome.SalvagedContentOnly;
        if (images.Count > 0) rep.Actions.Add($"Recovered {images.Count} JPEG image(s), one per page.");
        if (plain.Length > 0) rep.Actions.Add("Recovered the text drawn by the page content streams, as plain text pages.");
        rep.Losses.Add("Page layout, fonts, vector graphics and non-JPEG images could not be recovered.");
        rep.Losses.Add("Text that used custom font encodings may be unreadable.");
    }

    /// <summary>Byte ranges between "stream" and "endstream" keywords.</summary>
    private static IEnumerable<(int start, int end)> Streams(byte[] b)
    {
        int i = 0;
        while (true)
        {
            int s = b.AsSpan(i).IndexOf("stream"u8);
            if (s < 0) yield break;
            s += i;
            // Skip "endstream" matches.
            if (s >= 3 && b[s - 3] == 'e' && b[s - 2] == 'n' && b[s - 1] == 'd') { i = s + 6; continue; }
            int start = s + 6;
            if (start < b.Length && b[start] == '\r') start++;
            if (start < b.Length && b[start] == '\n') start++;
            int e = b.AsSpan(start).IndexOf("endstream"u8);
            if (e < 0) { yield return (start, b.Length); yield break; }
            int end = start + e;
            while (end > start && (b[end - 1] == '\n' || b[end - 1] == '\r')) end--;
            yield return (start, end);
            i = start + e + 9;
        }
    }

    private static byte[]? TryInflate(ReadOnlySpan<byte> data)
    {
        if (data.Length < 3) return null;
        try
        {
            using var input = new MemoryStream(data.ToArray());
            using var z = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[81920];
            int n;
            try { while ((n = z.Read(buf)) > 0) { output.Write(buf, 0, n); if (output.Length > 64 << 20) break; } }
            catch (InvalidDataException) { /* truncated stream: keep what decoded */ }
            return output.Length > 0 ? output.ToArray() : null;
        }
        catch { return null; }
    }

    private static bool LooksLikeContent(ReadOnlySpan<byte> data)
    {
        var s = Encoding.Latin1.GetString(data[..Math.Min(data.Length, 2048)]);
        return s.Contains("BT") && (s.Contains("Tj") || s.Contains("TJ"));
    }

    /// <summary>Literal strings shown by Tj/TJ/'/" between BT…ET, with line breaks at Td/TD/T*.</summary>
    public static string ExtractShownText(byte[] content)
    {
        var s = Encoding.Latin1.GetString(content);
        if (!s.Contains("BT")) return "";
        var sb = new StringBuilder();
        foreach (Match bt in TextObject().Matches(s))
        {
            foreach (Match tok in TextToken().Matches(bt.Groups[1].Value))
            {
                if (tok.Groups["str"].Success) sb.Append(Unescape(tok.Groups["str"].Value));
                else if (tok.Groups["hex"].Success) sb.Append(Hex(tok.Groups["hex"].Value));
                else if (tok.Groups["op"].Value is "Td" or "TD" or "T*" or "'" or "\"") sb.Append('\n');
                else if (tok.Groups["num"].Success && double.TryParse(tok.Groups["num"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var kern) && kern < -200) sb.Append(' ');
            }
            sb.Append('\n');
        }
        var lines = sb.ToString().Split('\n').Select(l => l.TrimEnd()).Where(l => l.Count(char.IsLetterOrDigit) >= 1);
        var text = string.Join("\n", lines);
        // Mostly unreadable (custom encodings)? Then it's noise, not text.
        int printable = text.Count(c => c >= 32 && c < 127 || char.IsLetter(c));
        return text.Length == 0 || printable < text.Length * 0.8 ? "" : text;
    }

    [GeneratedRegex(@"\bBT\b(.*?)\bET\b", RegexOptions.Singleline)] private static partial Regex TextObject();
    [GeneratedRegex(@"\((?<str>(?:\\.|[^\\)])*)\)|<(?<hex>[0-9A-Fa-f\s]+)>|(?<op>T[dDj*J]|'|"")|(?<num>-?\d*\.?\d+)")] private static partial Regex TextToken();

    private static string Unescape(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            char c = s[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': break;
                case 't': sb.Append('\t'); break;
                case '(': case ')': case '\\': sb.Append(c); break;
                default:
                    if (c is >= '0' and <= '7')
                    {
                        int v = 0, k = 0;
                        while (k < 3 && i < s.Length && s[i] is >= '0' and <= '7') { v = v * 8 + (s[i] - '0'); i++; k++; }
                        i--;
                        sb.Append((char)v);
                    }
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Hex(string h)
    {
        h = new string(h.Where(Uri.IsHexDigit).ToArray());
        if (h.Length % 2 == 1) h += "0";
        var bytes = Convert.FromHexString(h);
        // Two-byte codes (CID fonts) can't be decoded without the font; only single-byte text is kept.
        return bytes.All(b => b >= 32 && b < 127) ? Encoding.Latin1.GetString(bytes) : "";
    }
}

/// <summary>Lays plain text out on A4 pages as real text (Helvetica, WinAnsi characters; others via a system font).</summary>
public static unsafe class TextPages
{
    public static void Append(PdfDocument doc, string text, string? heading = null, float fontSize = 11)
    {
        const float W = 595, H = 842, M = 56;
        float lineH = fontSize * 1.35f;
        var lines = new List<(string text, float size)>();
        if (heading != null) { lines.Add((heading, 16)); lines.Add(("", fontSize)); }
        IntPtr font = IntPtr.Zero;
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            if (para.Length == 0) { lines.Add(("", fontSize)); continue; }
            var words = para.Split(' ');
            var cur = new StringBuilder();
            foreach (var w in words)
            {
                var trial = cur.Length == 0 ? w : cur + " " + w;
                if (trial.Length * fontSize * 0.5f > W - 2 * M && cur.Length > 0) { lines.Add((cur.ToString(), fontSize)); cur.Clear().Append(w); }
                else { cur.Clear().Append(trial); }
            }
            lines.Add((cur.ToString(), fontSize));
        }
        int idx = 0;
        while (idx < lines.Count)
        {
            int page = doc.PageCount;
            doc.InsertBlankPage(page, W, H);
            doc.EditPage(page, "Text", p =>
            {
                float y = H - M;
                while (idx < lines.Count && y - lines[idx].size * 1.35f > M)
                {
                    var (t, size) = lines[idx++];
                    y -= size * 1.35f;
                    if (t.Length == 0) continue;
                    font = Editing.FontResolver.IsWinAnsi(t) ? doc.GetOrLoadStandardFont("Helvetica")
                        : (Editing.FontResolver.FindSubstitute("Arial", false, false, false, false) is { } face ? doc.GetOrLoadSystemFont(face) : doc.GetOrLoadStandardFont("Helvetica"));
                    foreach (var (piece, dx) in Editing.TextEditor.Pieces(doc, font, size, t))
                    {
                        var obj = FPDFPageObj_CreateTextObj(doc.Handle, font, size);
                        fixed (char* c = piece + "\0") FPDFText_SetText(obj, c);
                        FPDFPageObj_Transform(obj, 1, 0, 0, 1, M + dx, y);
                        FPDFPage_InsertObject(p, obj);
                    }
                }
                return true;
            });
        }
        _ = lineH;
    }
}
