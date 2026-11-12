using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using PdfStudio.Core.Editing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;

namespace PdfStudio.Core.Tools;

public enum PdfALevel { A1b, A2b, A2u, A3b }

public static class PdfALevels
{
    public static int Part(this PdfALevel l) => l == PdfALevel.A1b ? 1 : l == PdfALevel.A3b ? 3 : 2;
    public static string Conformance(this PdfALevel l) => l == PdfALevel.A2u ? "U" : "B";
    public static string Label(this PdfALevel l) => l switch
    {
        PdfALevel.A1b => "PDF/A-1b (ISO 19005-1, basic)",
        PdfALevel.A2u => "PDF/A-2u (ISO 19005-2, Unicode text)",
        PdfALevel.A3b => "PDF/A-3b (ISO 19005-3, allows attachments)",
        _ => "PDF/A-2b (ISO 19005-2, basic) — recommended",
    };
    public static string VeraFlavour(this PdfALevel l) => l switch { PdfALevel.A1b => "1b", PdfALevel.A2u => "2u", PdfALevel.A3b => "3b", _ => "2b" };
}

public enum PdfAIssueSeverity { Info, Warning, Error }
public sealed record PdfAIssue(string Rule, string Message, PdfAIssueSeverity Severity = PdfAIssueSeverity.Error);

public sealed class PdfAValidation
{
    public PdfALevel Level { get; init; }
    public List<PdfAIssue> Issues { get; } = new();
    public bool InternalChecksPassed => Issues.All(i => i.Severity != PdfAIssueSeverity.Error);
    /// <summary>veraPDF's verdict when veraPDF is installed; null when it isn't available.</summary>
    public bool? ExternalPassed { get; set; }
    public string? ExternalValidator { get; set; }
    public string? ExternalReport { get; set; }

    /// <summary>A file is called compliant only when the industry-reference validator says so.</summary>
    public string Verdict => ExternalPassed switch
    {
        true => $"Validated as {Level.Label()} by {ExternalValidator}.",
        false => $"{ExternalValidator} reports that the file does not conform to {Level.Label()}.",
        null when InternalChecksPassed => $"PDF Studio's checks for {Level.Label()} passed. Install veraPDF (free) for full ISO validation; until then the file is not certified as compliant.",
        _ => $"The file does not meet {Level.Label()}: {Issues.Count(i => i.Severity == PdfAIssueSeverity.Error)} problem(s) remain.",
    };
}

public sealed class PdfAResult
{
    public List<string> Fixes { get; } = new();
    public PdfAValidation Validation { get; init; } = new();
    public string OutputPath { get; init; } = "";
}

/// <summary>
/// Converts PDFs to PDF/A by fixing the document in place (no rasterising): removes encryption, JavaScript and forbidden
/// actions; embeds missing fonts using installed, metric-compatible TrueType fonts; adds an sRGB output intent and XMP
/// identification metadata kept consistent with the Info dictionary; fixes annotation flags, LZW streams, transfer
/// functions and image interpolation; optionally builds ToUnicode maps (level U). Then validates the result.
/// Problems that can't be fixed without changing the page's appearance (e.g. transparency for PDF/A-1, CMYK colour with an
/// RGB output intent, unembeddable CID fonts) are reported, never hidden.
/// </summary>
public static class PdfAConverter
{
    public static PdfAResult Convert(string inputPath, string outputPath, PdfALevel level, string? password = null, string? veraPdfPath = null, CancellationToken ct = default)
    {
        if (Path.GetFullPath(inputPath).Equals(Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a new file name for the PDF/A copy.");
        var fixes = new List<string>();
        var tmp = outputPath + ".tmp";
        string xmp;
        try
        {
            string producer = FinalProducer("PDF Studio");
            using (var doc = password == null ? PdfReader.Open(inputPath, PdfDocumentOpenMode.Modify) : PdfReader.Open(inputPath, password, PdfDocumentOpenMode.Modify))
            {
                if (doc.SecuritySettings.IsEncrypted || password != null)
                {
                    doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
                    fixes.Add("Removed encryption (PDF/A doesn't allow it).");
                }
                ct.ThrowIfCancellationRequested();
                var objects = doc.Internals.GetAllObjects();
                FixCatalog(doc, level, fixes);
                FixActions(doc, objects, fixes);
                FixAnnotations(doc, level, fixes);
                FixStreamsAndImages(objects, level, fixes);
                FontEmbedder.EmbedMissing(doc, objects, level, fixes, ct);
                FixOptionalContent(doc, level, fixes);
                FixEmbeddedFiles(doc, level, fixes);
                if (level == PdfALevel.A1b) TrySetVersion(doc, 14);
                AddOutputIntent(doc, fixes);
                xmp = PrepareMetadata(doc, level, producer, fixes);
                doc.Save(tmp);
            }
            // PDFsharp always writes its own generic XMP on save; the correct PDF/A metadata is attached with a standard
            // incremental update (allowed by PDF/A), which replaces the catalog's /Metadata reference.
            IncrementalUpdate.ReplaceMetadata(tmp, Encoding.UTF8.GetBytes(xmp));
            File.Move(tmp, outputPath, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        var validation = PdfAValidator.Validate(outputPath, level, veraPdfPath);
        var result = new PdfAResult { Validation = validation, OutputPath = outputPath };
        result.Fixes.AddRange(fixes.Distinct());
        return result;
    }

    /// <summary>PDFsharp stamps its own Producer on save; a throwaway document tells us the exact final value.</summary>
    internal static string FinalProducer(string wanted)
    {
        using var probe = new PdfDocument();
        probe.AddPage();
        probe.Info.Elements.SetString("/Producer", wanted);
        using var ms = new MemoryStream();
        probe.Save(ms, false);
        return probe.Info.Elements.GetString("/Producer") is { Length: > 0 } p ? p : wanted;
    }

    private static void TrySetVersion(PdfDocument doc, int v)
    {
        var prop = typeof(PdfDocument).GetProperty("Version");
        try { prop?.SetValue(doc, v); } catch { }
    }

    // ------------------------------------------------------------------ catalog / actions

    private static readonly string[] ForbiddenActions = { "/Launch", "/Sound", "/Movie", "/ResetForm", "/ImportData", "/JavaScript", "/Hide", "/SetOCGState", "/Rendition", "/Trans", "/GoTo3DView", "/GoToE" };

    private static void FixCatalog(PdfDocument doc, PdfALevel level, List<string> fixes)
    {
        var cat = doc.Internals.Catalog;
        if (cat.Elements.GetDictionary("/Names") is { } names)
        {
            if (names.Elements.ContainsKey("/JavaScript")) { names.Elements.Remove("/JavaScript"); fixes.Add("Removed document JavaScript."); }
        }
        if (cat.Elements.ContainsKey("/AA")) { cat.Elements.Remove("/AA"); fixes.Add("Removed document-level automatic actions."); }
        if (cat.Elements.GetDictionary("/OpenAction") is { } oa && IsForbiddenAction(oa)) { cat.Elements.Remove("/OpenAction"); fixes.Add("Removed a forbidden open action."); }
        if (cat.Elements.ContainsKey("/NeedsRendering")) cat.Elements.Remove("/NeedsRendering");
        if (cat.Elements.GetDictionary("/AcroForm") is { } af)
        {
            if (af.Elements.ContainsKey("/XFA")) { af.Elements.Remove("/XFA"); fixes.Add("Removed XFA form data (not allowed in PDF/A)."); }
            if (af.Elements.GetBoolean("/NeedAppearances")) { af.Elements.SetBoolean("/NeedAppearances", false); fixes.Add("Turned off NeedAppearances (field appearances must be stored)."); }
        }
    }

    private static bool IsForbiddenAction(PdfDictionary a) => ForbiddenActions.Contains(a.Elements.GetName("/S"));

    private static void FixActions(PdfDocument doc, PdfObject[] objects, List<string> fixes)
    {
        int removed = 0;
        foreach (var o in objects)
        {
            if (o is not PdfDictionary d) continue;
            if (d.Elements.GetDictionary("/A") is { } a && IsForbiddenAction(a)) { d.Elements.Remove("/A"); removed++; }
            if (d.Elements.GetName("/Type") is "/Page" or "/Annot" || d.Elements.GetName("/FT").Length > 0)
                if (d.Elements.ContainsKey("/AA")) { d.Elements.Remove("/AA"); removed++; }
            if (d.Elements.GetDictionary("/Next") is { } n && IsForbiddenAction(n)) { d.Elements.Remove("/Next"); removed++; }
        }
        if (removed > 0) fixes.Add($"Removed {removed} forbidden action(s) (JavaScript, launch, sound, movie and similar).");
    }

    // ------------------------------------------------------------------ annotations

    private static readonly HashSet<string> AnnotsForbiddenA1 = new() { "/Sound", "/Movie", "/FileAttachment", "/3D", "/Screen", "/RichMedia" };
    private static readonly HashSet<string> AnnotsForbiddenA2 = new() { "/Sound", "/Movie", "/3D", "/Screen", "/RichMedia" };

    private static void FixAnnotations(PdfDocument doc, PdfALevel level, List<string> fixes)
    {
        int flags = 0, removed = 0, noAp = 0;
        foreach (var page in doc.Pages)
        {
            if (page.Elements.GetArray("/Annots") is not { } annots) continue;
            for (int i = annots.Elements.Count - 1; i >= 0; i--)
            {
                if (annots.Elements.GetDictionary(i) is not { } a) continue;
                var sub = a.Elements.GetName("/Subtype");
                var forbidden = level == PdfALevel.A1b ? AnnotsForbiddenA1 : AnnotsForbiddenA2;
                if (forbidden.Contains(sub) || (level == PdfALevel.A2b || level == PdfALevel.A2u) && sub == "/FileAttachment")
                { annots.Elements.RemoveAt(i); removed++; continue; }
                if (sub is not ("/Link" or "/Popup") && !a.Elements.ContainsKey("/AP"))
                {
                    // Can't invent an appearance faithfully: the annotation is removed and reported.
                    annots.Elements.RemoveAt(i); noAp++; continue;
                }
                if (sub != "/Popup")
                {
                    int f = a.Elements.GetInteger("/F");
                    int nf = (f | 4) & ~(1 | 2 | 32); // Print on; Invisible, Hidden, NoView off
                    if (nf != f) { a.Elements.SetInteger("/F", nf); flags++; }
                }
                if (level == PdfALevel.A1b && a.Elements.ContainsKey("/CA") && a.Elements.GetReal("/CA") < 1) { a.Elements.SetReal("/CA", 1); flags++; }
                // Only the normal appearance may be present in PDF/A.
                if (a.Elements.GetDictionary("/AP") is { } ap) { ap.Elements.Remove("/R"); ap.Elements.Remove("/D"); }
            }
        }
        if (flags > 0) fixes.Add($"Set the print flag on {flags} annotation(s) and cleared hidden/invisible flags.");
        if (removed > 0) fixes.Add($"Removed {removed} multimedia/attachment annotation(s) not allowed in this PDF/A level.");
        if (noAp > 0) fixes.Add($"Removed {noAp} annotation(s) that had no stored appearance (PDF/A requires one).");
    }

    // ------------------------------------------------------------------ streams, images, graphics states

    private static void FixStreamsAndImages(PdfObject[] objects, PdfALevel level, List<string> fixes)
    {
        int lzw = 0, interp = 0, tr = 0, alt = 0;
        foreach (var o in objects)
        {
            if (o is not PdfDictionary d) continue;
            if (d.Stream != null && HasFilter(d, "/LZWDecode"))
            {
                if (d.Stream.TryUncompress()) { d.Stream.Zip(); lzw++; }
            }
            if (d.Elements.GetName("/Subtype") == "/Image")
            {
                if (d.Elements.GetBoolean("/Interpolate")) { d.Elements.SetBoolean("/Interpolate", false); interp++; }
                if (d.Elements.ContainsKey("/Alternates")) { d.Elements.Remove("/Alternates"); alt++; }
                if (d.Elements.ContainsKey("/OPI")) { d.Elements.Remove("/OPI"); alt++; }
            }
            if (d.Elements.GetName("/Subtype") == "/Form" && d.Elements.ContainsKey("/OPI")) { d.Elements.Remove("/OPI"); alt++; }
            if (d.Elements.GetName("/Type") == "/ExtGState" || d.Elements.ContainsKey("/TR") || d.Elements.ContainsKey("/HTP"))
            {
                foreach (var k in new[] { "/TR", "/HTP" }) if (d.Elements.ContainsKey(k)) { d.Elements.Remove(k); tr++; }
                if (d.Elements.ContainsKey("/TR2") && d.Elements.GetName("/TR2") != "/Default") { d.Elements.Remove("/TR2"); tr++; }
            }
        }
        if (lzw > 0) fixes.Add($"Re-encoded {lzw} LZW-compressed stream(s) with Flate.");
        if (interp > 0) fixes.Add($"Turned off image interpolation on {interp} image(s).");
        if (tr > 0) fixes.Add($"Removed {tr} transfer-function/halftone setting(s).");
        if (alt > 0) fixes.Add($"Removed {alt} alternate-image/OPI reference(s).");
    }

    internal static bool HasFilter(PdfDictionary d, string filter)
    {
        var f = d.Elements["/Filter"];
        if (f is PdfReference r) f = r.Value;
        return f switch
        {
            PdfName n => n.Value == filter,
            PdfArray a => a.Elements.OfType<PdfName>().Any(x => x.Value == filter),
            _ => false,
        };
    }

    // ------------------------------------------------------------------ optional content, attachments

    private static void FixOptionalContent(PdfDocument doc, PdfALevel level, List<string> fixes)
    {
        var cat = doc.Internals.Catalog;
        if (cat.Elements.GetDictionary("/OCProperties") is not { } ocp) return;
        if (level == PdfALevel.A1b) { cat.Elements.Remove("/OCProperties"); fixes.Add("Removed optional-content (layer) definitions, which PDF/A-1 doesn't support; all layers now show."); return; }
        var configs = new List<PdfDictionary>();
        if (ocp.Elements.GetDictionary("/D") is { } d) configs.Add(d);
        if (ocp.Elements.GetArray("/Configs") is { } arr) configs.AddRange(arr.Elements.Select((_, i) => arr.Elements.GetDictionary(i)).OfType<PdfDictionary>());
        int k = 0;
        foreach (var c in configs)
        {
            if (!c.Elements.ContainsKey("/Name")) { c.Elements.SetString("/Name", k == 0 ? "Default" : "Configuration " + k); fixes.Add("Named the layer configuration(s)."); }
            if (c.Elements.ContainsKey("/AS")) { c.Elements.Remove("/AS"); fixes.Add("Removed automatic layer state changes."); }
            k++;
        }
    }

    private static void FixEmbeddedFiles(PdfDocument doc, PdfALevel level, List<string> fixes)
    {
        var cat = doc.Internals.Catalog;
        if (cat.Elements.GetDictionary("/Names") is not { } names || !names.Elements.ContainsKey("/EmbeddedFiles")) return;
        if (level != PdfALevel.A3b) { names.Elements.Remove("/EmbeddedFiles"); fixes.Add("Removed attached files (allowed only in PDF/A-3)."); return; }
        // PDF/A-3: every file specification needs AFRelationship and must be listed in the catalog's AF array.
        var af = cat.Elements.GetArray("/AF") ?? new PdfArray(doc);
        foreach (var o in doc.Internals.GetAllObjects().OfType<PdfDictionary>().Where(x => x.Elements.GetName("/Type") == "/Filespec"))
        {
            if (!o.Elements.ContainsKey("/AFRelationship")) o.Elements.SetName("/AFRelationship", "/Unspecified");
            if (o.Elements.GetDictionary("/EF")?.Elements.GetDictionary("/F") is { } ef && !ef.Elements.ContainsKey("/Subtype")) ef.Elements.SetName("/Subtype", "/application#2Foctet-stream");
            if (o.Reference != null && !af.Elements.Contains(o.Reference)) af.Elements.Add(o.Reference);
        }
        cat.Elements["/AF"] = af;
        fixes.Add("Marked attached files with their relationship to the document (PDF/A-3).");
    }

    // ------------------------------------------------------------------ output intent & metadata

    private static void AddOutputIntent(PdfDocument doc, List<string> fixes)
    {
        var cat = doc.Internals.Catalog;
        if (cat.Elements.GetArray("/OutputIntents") is { } existing)
            foreach (var oi in existing.Elements.Select((_, i) => existing.Elements.GetDictionary(i)).OfType<PdfDictionary>())
                if (oi.Elements.GetName("/S") == "/GTS_PDFA1" && oi.Elements.GetDictionary("/DestOutputProfile") != null) return;
        var icc = IccProfiles.Srgb();
        var profile = new PdfDictionary(doc);
        profile.CreateStream(icc);
        profile.Elements.SetInteger("/N", 3);
        doc.Internals.AddObject(profile);
        var intent = new PdfDictionary(doc);
        intent.Elements.SetName("/Type", "/OutputIntent");
        intent.Elements.SetName("/S", "/GTS_PDFA1");
        intent.Elements.SetString("/OutputConditionIdentifier", "sRGB IEC61966-2.1");
        intent.Elements.SetString("/Info", "sRGB IEC61966-2.1");
        intent.Elements["/DestOutputProfile"] = profile.Reference;
        doc.Internals.AddObject(intent);
        var arr = new PdfArray(doc);
        arr.Elements.Add(intent.Reference!);
        cat.Elements["/OutputIntents"] = arr;
        fixes.Add("Added an sRGB colour output intent.");
    }

    private static string PrepareMetadata(PdfDocument doc, PdfALevel level, string producer, List<string> fixes)
    {
        var info = doc.Info;
        string? Get(string k) { var v = info.Elements.GetString(k); return string.IsNullOrWhiteSpace(v) ? null : v; }
        var title = Get("/Title"); var author = Get("/Author"); var subject = Get("/Subject"); var keywords = Get("/Keywords"); var creator = Get("/Creator");
        var created = info.CreationDate == DateTime.MinValue ? DateTime.Now : info.CreationDate;
        var modified = DateTime.Now;
        // Rewrite Info with exactly the values mirrored in XMP (PDF/A requires them to agree).
        foreach (var k in info.Elements.Keys.ToList()) info.Elements.Remove(k);
        if (title != null) info.Elements.SetString("/Title", title);
        if (author != null) info.Elements.SetString("/Author", author);
        if (subject != null) info.Elements.SetString("/Subject", subject);
        if (keywords != null) info.Elements.SetString("/Keywords", keywords);
        if (creator != null) info.Elements.SetString("/Creator", creator);
        info.Elements.SetString("/Producer", "PDF Studio");
        info.CreationDate = Trunc(created);
        info.ModificationDate = Trunc(modified);
        fixes.Add($"Wrote PDF/A identification metadata (part {level.Part()}, conformance {level.Conformance()}) consistent with the document information.");
        return Xmp.Build(level, title, author, subject, keywords, creator, producer, Trunc(created), Trunc(modified));
    }

    private static DateTime Trunc(DateTime d) => new(d.Year, d.Month, d.Day, d.Hour, d.Minute, d.Second, d.Kind);
}

/// <summary>
/// Appends an incremental update to a classic-xref PDF: a new metadata stream and a new version of the catalog that
/// points at it. The original bytes are untouched (incremental updates are permitted by every PDF/A part).
/// </summary>
public static partial class IncrementalUpdate
{
    public static void ReplaceMetadata(string path, byte[] xmp)
    {
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.Latin1.GetString(bytes);
        int sx = text.LastIndexOf("startxref", StringComparison.Ordinal);
        if (sx < 0) throw new InvalidDataException("No startxref.");
        long prev = long.Parse(Regex.Match(text[sx..], @"startxref\s+(\d+)").Groups[1].Value);
        int tr = text.LastIndexOf("trailer", sx, StringComparison.Ordinal);
        if (tr < 0) throw new InvalidDataException("Cross-reference streams aren't supported here.");
        var trailer = Balanced(text, text.IndexOf("<<", tr, StringComparison.Ordinal));
        int size = int.Parse(Regex.Match(trailer, @"/Size\s+(\d+)").Groups[1].Value);
        var root = Regex.Match(trailer, @"/Root\s+(\d+)\s+(\d+)\s+R");
        int rootNum = int.Parse(root.Groups[1].Value), rootGen = int.Parse(root.Groups[2].Value);
        var info = Regex.Match(trailer, @"/Info\s+\d+\s+\d+\s+R");
        var id = Regex.Match(trailer, @"/ID\s*\[[^\]]*\]");
        // Latest version of the catalog object.
        var objMatches = Regex.Matches(text, $@"(?<![0-9]){rootNum}\s+{rootGen}\s+obj\s*");
        if (objMatches.Count == 0) throw new InvalidDataException("Catalog not found.");
        var catStart = objMatches[^1].Index + objMatches[^1].Length;
        var catalog = Balanced(text, text.IndexOf("<<", catStart, StringComparison.Ordinal));
        int metaNum = size;
        var newCatalog = Regex.IsMatch(catalog, @"/Metadata\s+\d+\s+\d+\s+R")
            ? Regex.Replace(catalog, @"/Metadata\s+\d+\s+\d+\s+R", $"/Metadata {metaNum} 0 R")
            : catalog[..^2] + $"/Metadata {metaNum} 0 R>>";
        using var o = new MemoryStream();
        o.Write(bytes);
        void W(string s) => o.Write(Encoding.Latin1.GetBytes(s));
        if (bytes[^1] != '\n') W("\n");
        long metaOff = o.Position;
        W($"{metaNum} 0 obj\n<</Type/Metadata/Subtype/XML/Length {xmp.Length}>>\nstream\n");
        o.Write(xmp);
        W("\nendstream\nendobj\n");
        long catOff = o.Position;
        W($"{rootNum} {rootGen} obj\n{newCatalog}\nendobj\n");
        long xrefOff = o.Position;
        var entries = new SortedDictionary<int, (long off, int gen)> { [rootNum] = (catOff, rootGen), [metaNum] = (metaOff, 0) };
        W("xref\n");
        foreach (var (num, (off, gen)) in entries) W($"{num} 1\n{off:D10} {gen:D5} n\r\n");
        W($"trailer\n<</Size {metaNum + 1}/Root {rootNum} {rootGen} R{(info.Success ? info.Value : "")}{(id.Success ? id.Value : "")}/Prev {prev}>>\nstartxref\n{xrefOff}\n%%EOF\n");
        File.WriteAllBytes(path, o.ToArray());
    }

    /// <summary>The balanced &lt;&lt; … &gt;&gt; dictionary starting at <paramref name="start"/> (skips strings).</summary>
    private static string Balanced(string s, int start)
    {
        int depth = 0;
        for (int i = start; i < s.Length - 1; i++)
        {
            char c = s[i];
            if (c == '(') { int p = 1; i++; while (i < s.Length && p > 0) { if (s[i] == '\\') i++; else if (s[i] == '(') p++; else if (s[i] == ')') p--; i++; } i--; continue; }
            if (c == '<' && s[i + 1] == '<') { depth++; i++; continue; }
            if (c == '>' && s[i + 1] == '>') { depth--; i++; if (depth == 0) return s[start..(i + 1)]; continue; }
        }
        throw new InvalidDataException("Unbalanced dictionary.");
    }
}

/// <summary>XMP packet for PDF/A identification and the Dublin Core / XMP / PDF mirrors of the Info dictionary.</summary>
public static class Xmp
{
    public static string Build(PdfALevel level, string? title, string? author, string? subject, string? keywords, string? creatorTool, string producer, DateTime created, DateTime modified)
    {
        static string E(string s) => SecurityElement.Escape(s) ?? "";
        static string D(DateTime d)
        {
            var off = TimeZoneInfo.Local.GetUtcOffset(d);
            return d.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + (off == TimeSpan.Zero ? "Z" : (off < TimeSpan.Zero ? "-" : "+") + off.ToString("hh\\:mm"));
        }
        var sb = new StringBuilder();
        sb.Append("<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
        sb.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");
        sb.Append("<rdf:Description rdf:about=\"\" xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\">\n");
        sb.Append($"<pdfaid:part>{level.Part()}</pdfaid:part>\n<pdfaid:conformance>{level.Conformance()}</pdfaid:conformance>\n</rdf:Description>\n");
        sb.Append("<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n<dc:format>application/pdf</dc:format>\n");
        if (title != null) sb.Append($"<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">{E(title)}</rdf:li></rdf:Alt></dc:title>\n");
        if (author != null) sb.Append($"<dc:creator><rdf:Seq><rdf:li>{E(author)}</rdf:li></rdf:Seq></dc:creator>\n");
        if (subject != null) sb.Append($"<dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">{E(subject)}</rdf:li></rdf:Alt></dc:description>\n");
        sb.Append("</rdf:Description>\n");
        sb.Append("<rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\">\n");
        sb.Append($"<xmp:CreateDate>{D(created)}</xmp:CreateDate>\n<xmp:ModifyDate>{D(modified)}</xmp:ModifyDate>\n<xmp:MetadataDate>{D(modified)}</xmp:MetadataDate>\n");
        if (creatorTool != null) sb.Append($"<xmp:CreatorTool>{E(creatorTool)}</xmp:CreatorTool>\n");
        sb.Append("</rdf:Description>\n");
        sb.Append("<rdf:Description rdf:about=\"\" xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\">\n");
        sb.Append($"<pdf:Producer>{E(producer)}</pdf:Producer>\n");
        if (keywords != null) sb.Append($"<pdf:Keywords>{E(keywords)}</pdf:Keywords>\n");
        sb.Append("</rdf:Description>\n</rdf:RDF>\n</x:xmpmeta>\n");
        sb.Append(new string(' ', 2000)).Append('\n');
        sb.Append("<?xpacket end=\"w\"?>");
        return sb.ToString();
    }
}

/// <summary>A standard sRGB ICC v2 display profile, generated (no file to ship or license).</summary>
public static class IccProfiles
{
    private static byte[]? _srgb;

    public static byte[] Srgb() => _srgb ??= BuildSrgb();

    private static byte[] BuildSrgb()
    {
        var tags = new List<(string sig, byte[] data)>
        {
            ("desc", Desc("sRGB IEC61966-2.1")),
            ("cprt", Text("No copyright, use freely")),
            ("wtpt", Xyz(0.9642, 1.0, 0.8249)),
            ("rXYZ", Xyz(0.4361, 0.2225, 0.0139)),
            ("gXYZ", Xyz(0.3851, 0.7169, 0.0971)),
            ("bXYZ", Xyz(0.1431, 0.0606, 0.7141)),
        };
        var trc = SrgbCurve();
        tags.Add(("rTRC", trc)); tags.Add(("gTRC", trc)); tags.Add(("bTRC", trc));
        int tableSize = 4 + tags.Count * 12;
        var body = new MemoryStream();
        var entries = new List<(string sig, int off, int len)>();
        var offsets = new Dictionary<byte[], int>(ReferenceEqualityComparer.Instance);
        int start = 128 + tableSize;
        foreach (var (sig, data) in tags)
        {
            if (!offsets.TryGetValue(data, out int off))
            {
                while ((start + body.Length) % 4 != 0) body.WriteByte(0);
                off = start + (int)body.Length;
                body.Write(data);
                offsets[data] = off;
            }
            entries.Add((sig, off, data.Length));
        }
        while ((start + body.Length) % 4 != 0) body.WriteByte(0);
        int total = start + (int)body.Length;
        var o = new MemoryStream();
        void U32(uint v) { o.WriteByte((byte)(v >> 24)); o.WriteByte((byte)(v >> 16)); o.WriteByte((byte)(v >> 8)); o.WriteByte((byte)v); }
        void Sig(string s) => o.Write(Encoding.ASCII.GetBytes(s));
        U32((uint)total); U32(0); U32(0x02100000); Sig("mntr"); Sig("RGB "); Sig("XYZ ");
        o.Write(new byte[] { 0x07, 0xD0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0 }); // 2000-01-01
        Sig("acsp"); U32(0); U32(0); U32(0); U32(0); U32(0); U32(0); U32(0); // platform, flags, manufacturer, model, attributes(8), intent
        foreach (var v in new[] { 0.9642, 1.0, 0.8249 }) U32((uint)(int)Math.Round(v * 65536));
        U32(0);
        o.Write(new byte[44]);
        U32((uint)entries.Count);
        foreach (var (sig, off, len) in entries) { Sig(sig); U32((uint)off); U32((uint)len); }
        body.Position = 0; body.CopyTo(o);
        return o.ToArray();
    }

    private static byte[] Be(params uint[] v) { var b = new byte[v.Length * 4]; for (int i = 0; i < v.Length; i++) { b[i * 4] = (byte)(v[i] >> 24); b[i * 4 + 1] = (byte)(v[i] >> 16); b[i * 4 + 2] = (byte)(v[i] >> 8); b[i * 4 + 3] = (byte)v[i]; } return b; }
    private static uint S15(double v) => (uint)(int)Math.Round(v * 65536);
    private static byte[] Xyz(double x, double y, double z) => Encoding.ASCII.GetBytes("XYZ ").Concat(new byte[4]).Concat(Be(S15(x), S15(y), S15(z))).ToArray();
    private static byte[] Text(string s) => Encoding.ASCII.GetBytes("text").Concat(new byte[4]).Concat(Encoding.ASCII.GetBytes(s)).Concat(new byte[] { 0 }).ToArray();
    private static byte[] Desc(string s)
    {
        var ascii = Encoding.ASCII.GetBytes(s + "\0");
        return Encoding.ASCII.GetBytes("desc").Concat(new byte[4]).Concat(Be((uint)ascii.Length)).Concat(ascii)
            .Concat(Be(0, 0)).Concat(new byte[] { 0, 0, 0 }).Concat(new byte[67]).ToArray();
    }
    private static byte[] SrgbCurve()
    {
        const int n = 1024;
        var b = new List<byte>();
        b.AddRange(Encoding.ASCII.GetBytes("curv")); b.AddRange(new byte[4]); b.AddRange(Be(n));
        for (int i = 0; i < n; i++)
        {
            double c = i / (double)(n - 1);
            double l = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            ushort v = (ushort)Math.Round(l * 65535);
            b.Add((byte)(v >> 8)); b.Add((byte)v);
        }
        return b.ToArray();
    }
}

/// <summary>
/// Embeds missing simple fonts using installed TrueType fonts (metric-compatible substitutes: Arial/Liberation Sans for
/// Helvetica, Times New Roman/Liberation Serif for Times, Courier New/Liberation Mono for Courier), recomputing the widths
/// from the embedded program so they're consistent, and (level U) adds ToUnicode maps.
/// </summary>
internal static class FontEmbedder
{
    public static void EmbedMissing(PdfDocument doc, PdfObject[] objects, PdfALevel level, List<string> fixes, CancellationToken ct)
    {
        var fontFiles = new Dictionary<string, PdfDictionary>(); // face path → FontFile2 stream object
        int embedded = 0, toUnicode = 0;
        var unfixable = new HashSet<string>();
        foreach (var font in objects.OfType<PdfDictionary>().Where(d => d.Elements.GetName("/Type") == "/Font").ToList())
        {
            ct.ThrowIfCancellationRequested();
            var sub = font.Elements.GetName("/Subtype");
            if (sub is "/Type3") continue;
            if (sub == "/Type0")
            {
                var desc = font.Elements.GetArray("/DescendantFonts")?.Elements.GetDictionary(0)?.Elements.GetDictionary("/FontDescriptor");
                if (desc != null && !IsEmbedded(desc)) unfixable.Add(font.Elements.GetName("/BaseFont").TrimStart('/'));
                continue;
            }
            if (sub is not ("/Type1" or "/TrueType" or "/MMType1")) continue;
            var fd = font.Elements.GetDictionary("/FontDescriptor");
            if (fd == null || !IsEmbedded(fd))
            {
                if (Embed(doc, font, fontFiles)) embedded++;
                else unfixable.Add(font.Elements.GetName("/BaseFont").TrimStart('/'));
            }
            if (level == PdfALevel.A2u && !font.Elements.ContainsKey("/ToUnicode") && BuildToUnicode(doc, font)) toUnicode++;
        }
        if (embedded > 0) fixes.Add($"Embedded {embedded} font(s) that were missing, using installed metric-compatible fonts.");
        if (toUnicode > 0) fixes.Add($"Added Unicode mappings to {toUnicode} font(s) so their text can be extracted reliably.");
        foreach (var u in unfixable) fixes.Add($"WARNING: the font “{u}” isn't embedded and no suitable installed font was found.");
    }

    public static bool IsEmbedded(PdfDictionary fd) => fd.Elements.ContainsKey("/FontFile") || fd.Elements.ContainsKey("/FontFile2") || fd.Elements.ContainsKey("/FontFile3");

    private static bool Embed(PdfDocument doc, PdfDictionary font, Dictionary<string, PdfDictionary> fontFiles)
    {
        var baseName = font.Elements.GetName("/BaseFont").TrimStart('/');
        var (family, bold, italic) = FontResolver.ParsePdfFontName(baseName.Replace(",", "-"));
        bool symbolFont = family.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase);
        bool dingbats = family.Contains("Dingbat", StringComparison.OrdinalIgnoreCase);
        if (dingbats) return false; // no metric-compatible installed equivalent
        var face = symbolFont ? FontResolver.Find("Symbol", false, false)
            : FontResolver.Find(family, bold, italic) ?? FontResolver.FindSubstitute(family, bold, italic, FontResolver.LooksSerif(family) || family.StartsWith("Times", StringComparison.OrdinalIgnoreCase), FontResolver.LooksMono(family) || family.StartsWith("Courier", StringComparison.OrdinalIgnoreCase));
        if (face == null || !face.FilePath.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)) return false;
        var bytes = FontResolver.ReadFile(face);
        using var tf = SKTypeface.FromData(SKData.CreateCopy(bytes));
        if (tf == null) return false;
        using var skFont = new SKFont(tf, 1000);

        // Code → Unicode under the font's effective encoding.
        var map = Encodings.CodeToUnicode(font, symbolFont);
        var widths = new PdfArray(doc);
        for (int code = 0; code <= 255; code++)
        {
            int u = map[code];
            float w = 0;
            if (u > 0)
            {
                var g = skFont.GetGlyph(symbolFont ? 0xF000 + code : u);
                if (g == 0 && symbolFont) g = skFont.GetGlyph(u);
                if (g != 0) w = skFont.GetGlyphWidths(new[] { g })[0];
            }
            widths.Elements.Add(new PdfInteger((int)Math.Round(w)));
        }
        if (!fontFiles.TryGetValue(face.FilePath, out var file))
        {
            file = new PdfDictionary(doc);
            file.CreateStream(bytes);
            file.Stream.Zip();
            file.Elements.SetInteger("/Length1", bytes.Length);
            doc.Internals.AddObject(file);
            fontFiles[face.FilePath] = file;
        }
        var m = skFont.Metrics;
        var fd = new PdfDictionary(doc);
        var psName = Regex.Replace(face.PostScriptName.Length > 0 ? face.PostScriptName : face.FullName, @"[^A-Za-z0-9\-]", "");
        fd.Elements.SetName("/Type", "/FontDescriptor");
        fd.Elements.SetName("/FontName", "/" + psName);
        int flags = (symbolFont ? 4 : 32) | (italic ? 64 : 0) | (FontResolver.LooksSerif(face.Family) ? 2 : 0) | (FontResolver.LooksMono(face.Family) ? 1 : 0);
        fd.Elements.SetInteger("/Flags", flags);
        var bbox = new PdfArray(doc, new PdfInteger((int)m.XMin), new PdfInteger((int)m.Bottom), new PdfInteger((int)m.XMax), new PdfInteger((int)-m.Top));
        fd.Elements["/FontBBox"] = bbox;
        fd.Elements.SetInteger("/ItalicAngle", italic ? -12 : 0);
        fd.Elements.SetInteger("/Ascent", (int)-m.Ascent);
        fd.Elements.SetInteger("/Descent", (int)-m.Descent);
        fd.Elements.SetInteger("/CapHeight", (int)(m.CapHeight > 0 ? m.CapHeight : -m.Ascent * 0.7));
        fd.Elements.SetInteger("/StemV", bold ? 120 : 80);
        fd.Elements["/FontFile2"] = file.Reference;
        doc.Internals.AddObject(fd);

        font.Elements.SetName("/Subtype", "/TrueType");
        font.Elements.SetName("/BaseFont", "/" + psName);
        font.Elements.SetInteger("/FirstChar", 0);
        font.Elements.SetInteger("/LastChar", 255);
        font.Elements["/Widths"] = widths;
        font.Elements["/FontDescriptor"] = fd.Reference;
        if (symbolFont) font.Elements.Remove("/Encoding");
        else font.Elements["/Encoding"] = Encodings.WinAnsiWithDifferences(doc, font);
        return true;
    }

    private static bool BuildToUnicode(PdfDocument doc, PdfDictionary font)
    {
        var flags = font.Elements.GetDictionary("/FontDescriptor")?.Elements.GetInteger("/Flags") ?? 32;
        bool symbolic = (flags & 4) != 0 && font.Elements["/Encoding"] == null;
        if (symbolic) return false;
        var map = Encodings.CodeToUnicode(font, false);
        var sb = new StringBuilder();
        sb.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n");
        var pairs = Enumerable.Range(0, 256).Where(c => map[c] > 0).ToList();
        for (int i = 0; i < pairs.Count; i += 100)
        {
            var chunk = pairs.Skip(i).Take(100).ToList();
            sb.Append(chunk.Count).Append(" beginbfchar\n");
            foreach (var c in chunk) sb.Append($"<{c:X2}> <{map[c]:X4}>\n");
            sb.Append("endbfchar\n");
        }
        sb.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        var cmap = new PdfDictionary(doc);
        cmap.CreateStream(Encoding.ASCII.GetBytes(sb.ToString()));
        doc.Internals.AddObject(cmap);
        font.Elements["/ToUnicode"] = cmap.Reference;
        return true;
    }
}

/// <summary>Simple-font encodings: WinAnsi (cp1252), StandardEncoding (default for Type 1 fonts), Differences with common glyph names.</summary>
internal static class Encodings
{
    private static readonly Encoding Cp1252 = CodePagesEncoding();

    private static Encoding CodePagesEncoding()
    {
        try { return Encoding.GetEncoding(1252); }
        catch
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252);
        }
    }

    // StandardEncoding codes that differ from WinAnsi (PDF 32000 Annex D).
    private static readonly Dictionary<int, string> StandardOnly = new()
    {
        [0x27] = "quoteright", [0x60] = "quoteleft", [0xA1] = "exclamdown", [0xA2] = "cent", [0xA3] = "sterling", [0xA4] = "fraction", [0xA5] = "yen",
        [0xA6] = "florin", [0xA7] = "section", [0xA8] = "currency", [0xA9] = "quotesingle", [0xAA] = "quotedblleft", [0xAB] = "guillemotleft",
        [0xAC] = "guilsinglleft", [0xAD] = "guilsinglright", [0xAE] = "fi", [0xAF] = "fl", [0xB1] = "endash", [0xB2] = "dagger", [0xB3] = "daggerdbl",
        [0xB4] = "periodcentered", [0xB6] = "paragraph", [0xB7] = "bullet", [0xB8] = "quotesinglbase", [0xB9] = "quotedblbase", [0xBA] = "quotedblright",
        [0xBB] = "guillemotright", [0xBC] = "ellipsis", [0xBD] = "perthousand", [0xBF] = "questiondown", [0xC1] = "grave", [0xC2] = "acute",
        [0xC3] = "circumflex", [0xC4] = "tilde", [0xC5] = "macron", [0xC6] = "breve", [0xC7] = "dotaccent", [0xC8] = "dieresis", [0xCA] = "ring",
        [0xCB] = "cedilla", [0xCD] = "hungarumlaut", [0xCE] = "ogonek", [0xCF] = "caron", [0xD0] = "emdash", [0xE1] = "AE", [0xE3] = "ordfeminine",
        [0xE8] = "Lslash", [0xE9] = "Oslash", [0xEA] = "OE", [0xEB] = "ordmasculine", [0xF1] = "ae", [0xF5] = "dotlessi", [0xF8] = "lslash",
        [0xF9] = "oslash", [0xFA] = "oe", [0xFB] = "germandbls",
    };

    private static readonly Dictionary<string, int> NameToUnicode = BuildNames();

    private static Dictionary<string, int> BuildNames()
    {
        var d = new Dictionary<string, int>
        {
            ["quoteright"] = 0x2019, ["quoteleft"] = 0x2018, ["exclamdown"] = 0xA1, ["cent"] = 0xA2, ["sterling"] = 0xA3, ["fraction"] = 0x2044, ["yen"] = 0xA5,
            ["florin"] = 0x192, ["section"] = 0xA7, ["currency"] = 0xA4, ["quotesingle"] = 0x27, ["quotedblleft"] = 0x201C, ["guillemotleft"] = 0xAB,
            ["guilsinglleft"] = 0x2039, ["guilsinglright"] = 0x203A, ["fi"] = 0xFB01, ["fl"] = 0xFB02, ["endash"] = 0x2013, ["dagger"] = 0x2020, ["daggerdbl"] = 0x2021,
            ["periodcentered"] = 0xB7, ["paragraph"] = 0xB6, ["bullet"] = 0x2022, ["quotesinglbase"] = 0x201A, ["quotedblbase"] = 0x201E, ["quotedblright"] = 0x201D,
            ["guillemotright"] = 0xBB, ["ellipsis"] = 0x2026, ["perthousand"] = 0x2030, ["questiondown"] = 0xBF, ["grave"] = 0x60, ["acute"] = 0xB4,
            ["circumflex"] = 0x2C6, ["tilde"] = 0x2DC, ["macron"] = 0xAF, ["breve"] = 0x2D8, ["dotaccent"] = 0x2D9, ["dieresis"] = 0xA8, ["ring"] = 0x2DA,
            ["cedilla"] = 0xB8, ["hungarumlaut"] = 0x2DD, ["ogonek"] = 0x2DB, ["caron"] = 0x2C7, ["emdash"] = 0x2014, ["AE"] = 0xC6, ["ordfeminine"] = 0xAA,
            ["Lslash"] = 0x141, ["Oslash"] = 0xD8, ["OE"] = 0x152, ["ordmasculine"] = 0xBA, ["ae"] = 0xE6, ["dotlessi"] = 0x131, ["lslash"] = 0x142,
            ["oslash"] = 0xF8, ["oe"] = 0x153, ["germandbls"] = 0xDF, ["space"] = 0x20, ["minus"] = 0x2212, ["Euro"] = 0x20AC, ["trademark"] = 0x2122,
            ["copyright"] = 0xA9, ["registered"] = 0xAE, ["degree"] = 0xB0, ["plusminus"] = 0xB1, ["multiply"] = 0xD7, ["divide"] = 0xF7, ["hyphen"] = 0x2D,
        };
        // Plain ASCII letters/digits and the cp1252 range by their standard names where they equal the character.
        for (char c = 'A'; c <= 'Z'; c++) d[c.ToString()] = c;
        for (char c = 'a'; c <= 'z'; c++) d[c.ToString()] = c;
        string[] digits = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine" };
        for (int i = 0; i < 10; i++) d[digits[i]] = '0' + i;
        return d;
    }

    public static int[] CodeToUnicode(PdfDictionary font, bool symbolic)
    {
        var map = new int[256];
        var enc = font.Elements["/Encoding"];
        if (enc is PdfReference r) enc = r.Value;
        string baseEnc = enc switch
        {
            PdfName n => n.Value,
            PdfDictionary d => d.Elements.GetName("/BaseEncoding") is { Length: > 0 } b ? b : (font.Elements.GetName("/Subtype") == "/TrueType" ? "/WinAnsiEncoding" : "/StandardEncoding"),
            _ => font.Elements.GetName("/Subtype") == "/TrueType" ? "/WinAnsiEncoding" : "/StandardEncoding",
        };
        var bytes = new byte[1];
        for (int c = 32; c < 256; c++)
        {
            if (symbolic) { map[c] = c; continue; }
            bytes[0] = (byte)c;
            int u = Cp1252.GetString(bytes)[0];
            if (baseEnc == "/MacRomanEncoding") u = MacRoman(c);
            if (baseEnc == "/StandardEncoding")
            {
                if (StandardOnly.TryGetValue(c, out var name)) u = NameToUnicode[name];
                else if (c >= 0x80) u = 0;
            }
            map[c] = u == 0xFFFD ? 0 : u;
        }
        if (enc is PdfDictionary ed && ed.Elements.GetArray("/Differences") is { } diffs)
        {
            int code = 0;
            foreach (var item in diffs.Elements)
            {
                if (item is PdfInteger pi) code = pi.Value;
                else if (item is PdfName pn) { var name = pn.Value.TrimStart('/'); if (code < 256) map[code] = NameToUnicode.TryGetValue(name, out var u) ? u : UniName(name); code++; }
            }
        }
        return map;
    }

    private static int UniName(string name)
        => name.StartsWith("uni") && name.Length == 7 && int.TryParse(name[3..], NumberStyles.HexNumber, null, out var v) ? v : 0;

    private static int MacRoman(int c)
    {
        if (c < 128) return c;
        try { return Encoding.GetEncoding(10000).GetString(new[] { (byte)c })[0]; } catch { return 0; }
    }

    /// <summary>WinAnsi base with Differences for codes whose StandardEncoding glyph differs (keeps the same visible text).</summary>
    public static PdfItem WinAnsiWithDifferences(PdfDocument doc, PdfDictionary font)
    {
        var map = CodeToUnicode(font, false);
        var diffs = new PdfArray(doc);
        var bytes = new byte[1];
        for (int c = 32; c < 256; c++)
        {
            bytes[0] = (byte)c;
            int win = Cp1252.GetString(bytes)[0];
            if (map[c] == 0 || map[c] == win) continue;
            var name = NameToUnicode.FirstOrDefault(kv => kv.Value == map[c]).Key ?? $"uni{map[c]:X4}";
            diffs.Elements.Add(new PdfInteger(c));
            diffs.Elements.Add(new PdfName("/" + name));
        }
        if (diffs.Elements.Count == 0) return new PdfName("/WinAnsiEncoding");
        var d = new PdfDictionary(doc);
        d.Elements.SetName("/Type", "/Encoding");
        d.Elements.SetName("/BaseEncoding", "/WinAnsiEncoding");
        d.Elements["/Differences"] = diffs;
        return d;
    }
}

/// <summary>
/// PDF/A checks. PDF Studio's own checks cover the rules its converter fixes and the common failure causes; when veraPDF
/// (the PDF Association's reference validator) is installed, its verdict is authoritative and is the only basis on
/// which a file is called compliant.
/// </summary>
public static partial class PdfAValidator
{
    public static PdfAValidation Validate(string path, PdfALevel level, string? veraPdfPath = null)
    {
        var v = new PdfAValidation { Level = level };
        try { InternalChecks(path, level, v); }
        catch (Exception ex) { v.Issues.Add(new("parse", "The file could not be parsed for checking: " + ex.Message)); }
        var vera = veraPdfPath ?? FindVeraPdf();
        if (vera != null) RunVeraPdf(vera, path, level, v);
        return v;
    }

    private static void InternalChecks(string path, PdfALevel level, PdfAValidation v)
    {
        void Err(string rule, string msg) => v.Issues.Add(new(rule, msg));
        var raw = File.ReadAllBytes(path);
        var head = Encoding.Latin1.GetString(raw, 0, Math.Min(raw.Length, 64));
        if (!head.StartsWith("%PDF-")) Err("6.1.2", "The file doesn't start with a PDF header.");
        else
        {
            var lines = head.Split('\n');
            if (lines.Length < 2 || lines[1].Length < 5 || lines[1][0] != '%' || lines[1].Skip(1).Take(4).Any(c => c < 128)) Err("6.1.2", "The header isn't followed by a comment of at least four binary bytes.");
            if (level == PdfALevel.A1b && string.CompareOrdinal(head.Substring(5, 3), "1.4") > 0) Err("6.1.1", "PDF/A-1 requires PDF version 1.4 or lower.");
        }
        var tail = Encoding.Latin1.GetString(raw, Math.Max(0, raw.Length - 2048), Math.Min(raw.Length, 2048));
        if (!tail.TrimEnd().EndsWith("%%EOF")) Err("6.1.3", "Data follows the last end-of-file marker.");

        using var doc = PdfReader.Open(path, PdfDocumentOpenMode.Import);
        if (doc.SecuritySettings.IsEncrypted) Err("6.1.3", "The file is encrypted.");
        if (string.IsNullOrEmpty(doc.Internals.FirstDocumentID)) Err("6.1.3", "The trailer has no file identifier (ID).");
        var cat = doc.Internals.Catalog;
        var objects = doc.Internals.GetAllObjects();

        // Metadata
        var meta = cat.Elements.GetDictionary("/Metadata");
        if (meta?.Stream == null) Err("6.6.2", "There's no XMP metadata stream.");
        else
        {
            if (level == PdfALevel.A1b && meta.Elements.ContainsKey("/Filter")) Err("6.7.2", "The metadata stream must not be compressed in PDF/A-1.");
            var xmp = Encoding.UTF8.GetString(meta.Stream.UnfilteredValue);
            var part = XmpValue(xmp, "pdfaid:part"); var conf = XmpValue(xmp, "pdfaid:conformance");
            if (part != level.Part().ToString() || !string.Equals(conf, level.Conformance(), StringComparison.OrdinalIgnoreCase))
                Err("6.6.4", $"The XMP doesn't identify the file as PDF/A-{level.Part()}{level.Conformance().ToLowerInvariant()} (found part {part ?? "none"}, conformance {conf ?? "none"}).");
            void Same(string infoKey, string xmpKey)
            {
                var iv = doc.Info.Elements.GetString(infoKey);
                if (string.IsNullOrEmpty(iv)) return;
                var xv = XmpValue(xmp, xmpKey);
                if (xv == null || SecurityElement.Escape(iv) != xv && iv != xv) Err("6.6.3", $"Document information {infoKey.TrimStart('/')} doesn't match the XMP metadata.");
            }
            Same("/Title", "rdf:li"); Same("/Producer", "pdf:Producer"); Same("/Creator", "xmp:CreatorTool"); Same("/Keywords", "pdf:Keywords");
        }

        // Output intent
        bool hasIntent = false;
        int intentN = 0;
        if (cat.Elements.GetArray("/OutputIntents") is { } ois)
            for (int i = 0; i < ois.Elements.Count; i++)
                if (ois.Elements.GetDictionary(i) is { } oi && oi.Elements.GetName("/S") == "/GTS_PDFA1" && oi.Elements.GetDictionary("/DestOutputProfile") is { } prof)
                {
                    hasIntent = true;
                    intentN = prof.Elements.GetInteger("/N");
                    var icc = prof.Stream?.UnfilteredValue;
                    if (icc == null || icc.Length < 132 || Encoding.ASCII.GetString(icc, 36, 4) != "acsp") Err("6.2.3", "The output intent's ICC profile is invalid.");
                    else if (SKColorSpace.CreateIcc(icc) == null) Err("6.2.3", "The output intent's ICC profile can't be parsed.");
                }
        if (!hasIntent) Err("6.2.3", "There's no PDF/A output intent (colour profile).");

        // Catalog-level
        if (cat.Elements.GetDictionary("/Names")?.Elements.ContainsKey("/JavaScript") == true) Err("6.6.1", "The document contains JavaScript.");
        if (cat.Elements.GetDictionary("/AcroForm") is { } af)
        {
            if (af.Elements.ContainsKey("/XFA")) Err("6.4.2", "The form contains XFA data.");
            if (af.Elements.GetBoolean("/NeedAppearances")) Err("6.4.1", "NeedAppearances is set.");
        }
        if (cat.Elements.GetDictionary("/Names")?.Elements.ContainsKey("/EmbeddedFiles") == true && level != PdfALevel.A3b) Err("6.8", "The document has attached files (allowed only in PDF/A-3).");
        if (level == PdfALevel.A1b && cat.Elements.ContainsKey("/OCProperties")) Err("6.1.13", "Optional content (layers) isn't allowed in PDF/A-1.");

        bool usesCmyk = false, transparency = false;
        foreach (var o in objects)
        {
            if (o is not PdfDictionary d) continue;
            var type = d.Elements.GetName("/Type"); var sub = d.Elements.GetName("/Subtype");
            if (d.Elements.GetDictionary("/A") is { } a && Array.IndexOf(new[] { "/Launch", "/Sound", "/Movie", "/ResetForm", "/ImportData", "/JavaScript", "/Hide", "/SetOCGState", "/Rendition", "/Trans", "/GoTo3DView" }, a.Elements.GetName("/S")) >= 0)
                Err("6.6.1", $"A forbidden action ({a.Elements.GetName("/S").TrimStart('/')}) is present.");
            if (d.Stream != null && PdfAConverter.HasFilter(d, "/LZWDecode")) Err("6.1.7", "LZW compression is used.");
            if (sub == "/Image")
            {
                if (d.Elements.GetBoolean("/Interpolate")) Err("6.2.9", "An image has Interpolate set.");
                if (d.Elements.ContainsKey("/Alternates") || d.Elements.ContainsKey("/OPI")) Err("6.2.9", "An image has alternates or OPI references.");
                if (d.Elements.GetName("/ColorSpace") == "/DeviceCMYK") usesCmyk = true;
                if (d.Elements.ContainsKey("/SMask")) transparency = true;
            }
            if (sub == "/PS" || type == "/XObject" && sub == "/PS") Err("6.2.7", "A PostScript XObject is present.");
            if (type == "/ExtGState" || d.Elements.ContainsKey("/TR"))
            {
                if (d.Elements.ContainsKey("/TR") || d.Elements.ContainsKey("/HTP") || d.Elements.ContainsKey("/TR2") && d.Elements.GetName("/TR2") != "/Default") Err("6.2.5", "A graphics state uses transfer functions or halftones.");
                if (d.Elements.ContainsKey("/SMask") && d.Elements.GetName("/SMask") != "/None") transparency = true;
                if (d.Elements.ContainsKey("/CA") && d.Elements.GetReal("/CA") < 1 || d.Elements.ContainsKey("/ca") && d.Elements.GetReal("/ca") < 1) transparency = true;
                if (d.Elements.ContainsKey("/BM") && d.Elements.GetName("/BM") is not ("/Normal" or "/Compatible" or "")) transparency = true;
            }
            if (d.Elements.GetDictionary("/Group")?.Elements.GetName("/S") == "/Transparency") transparency = true;
            if (type == "/Font")
            {
                var name = d.Elements.GetName("/BaseFont").TrimStart('/');
                if (sub == "/Type3") continue;
                var fd = sub == "/Type0" ? d.Elements.GetArray("/DescendantFonts")?.Elements.GetDictionary(0)?.Elements.GetDictionary("/FontDescriptor") : d.Elements.GetDictionary("/FontDescriptor");
                if (fd == null || !FontEmbedder.IsEmbedded(fd)) Err("6.2.11.4", $"The font “{name}” isn't embedded.");
                if (sub is "/Type1" or "/TrueType" or "/MMType1" && !d.Elements.ContainsKey("/Widths")) Err("6.2.11.2", $"The font “{name}” has no Widths array.");
                if (sub == "/TrueType" && fd != null && (fd.Elements.GetInteger("/Flags") & 4) == 0)
                {
                    var enc = d.Elements["/Encoding"]; if (enc is PdfReference er) enc = er.Value;
                    var baseEnc = enc is PdfName en ? en.Value : enc is PdfDictionary ed ? ed.Elements.GetName("/BaseEncoding") : "";
                    if (baseEnc is not ("/WinAnsiEncoding" or "/MacRomanEncoding")) Err("6.2.11.6", $"The non-symbolic TrueType font “{name}” must use WinAnsi or MacRoman encoding.");
                }
                if (level == PdfALevel.A2u && !d.Elements.ContainsKey("/ToUnicode") && !(sub == "/Type0" && d.Elements.GetName("/Encoding") is "/Identity-H" && false))
                {
                    bool standardSimple = sub != "/Type0" && (fd == null || (fd.Elements.GetInteger("/Flags") & 4) == 0);
                    if (!standardSimple) Err("6.2.11.7", $"The font “{name}” has no ToUnicode map (required for level U).");
                }
            }
            if (type == "/Annot" || d.Elements.ContainsKey("/Rect") && d.Elements.ContainsKey("/Subtype") && d.Elements.GetName("/Subtype") is "/Widget" or "/Text" or "/Highlight" or "/Square" or "/Ink" or "/FreeText" or "/Stamp")
            {
                if (sub is "/Sound" or "/Movie" or "/3D" or "/Screen" or "/RichMedia" || sub == "/FileAttachment" && level != PdfALevel.A3b) Err("6.3.1", $"A {sub.TrimStart('/')} annotation isn't allowed.");
                if (sub is not ("/Popup" or "")) { int f = d.Elements.GetInteger("/F"); if ((f & 4) == 0 || (f & (1 | 2 | 32)) != 0) Err("6.3.2", "An annotation isn't set to print, or is hidden."); }
                if (sub is not ("/Link" or "/Popup" or "") && !d.Elements.ContainsKey("/AP")) Err("6.3.3", $"A {sub.TrimStart('/')} annotation has no appearance stream.");
            }
            if (d.Stream != null && (type == "" || sub == "/Form") && !d.Elements.ContainsKey("/Subtype") || sub == "/Form")
            {
                try
                {
                    var bytes = d.Stream?.UnfilteredValue;
                    if (bytes != null && bytes.Length < 8 << 20 && CmykOperator().IsMatch(Encoding.Latin1.GetString(bytes))) usesCmyk = true;
                }
                catch { }
            }
        }
        foreach (var page in doc.Pages)
        {
            foreach (var cs in page.Contents.Elements.OfType<PdfReference>().Select(r => r.Value).OfType<PdfDictionary>())
            {
                try { if (cs.Stream != null && CmykOperator().IsMatch(Encoding.Latin1.GetString(cs.Stream.UnfilteredValue))) usesCmyk = true; } catch { }
            }
            if (page.Elements.GetDictionary("/Group")?.Elements.GetName("/S") == "/Transparency") transparency = true;
        }
        if (usesCmyk && intentN == 3) Err("6.2.4", "Device CMYK colour is used but the output intent is RGB. Convert the colours, or use a CMYK output intent.");
        if (transparency && level == PdfALevel.A1b) Err("6.4", "The document uses transparency, which PDF/A-1 doesn't allow. Choose PDF/A-2b instead.");
    }

    [GeneratedRegex(@"(?:^|\s)(?:-?\d*\.?\d+\s+){4}[kK](?=\s|$)|/DeviceCMYK\s+(?:cs|CS)\b", RegexOptions.Multiline)] private static partial Regex CmykOperator();

    private static string? XmpValue(string xmp, string tag)
    {
        var m = Regex.Match(xmp, $@"<{Regex.Escape(tag)}(?:\s[^>]*)?>([^<]*)</{Regex.Escape(tag)}>");
        if (m.Success) return m.Groups[1].Value.Trim();
        var a = Regex.Match(xmp, $@"{Regex.Escape(tag)}=""([^""]*)""");
        return a.Success ? a.Groups[1].Value : null;
    }

    // ------------------------------------------------------------------ veraPDF

    public static string? FindVeraPdf()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "verapdf.bat", "verapdf.exe" } : new[] { "verapdf" };
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).ToList();
        if (OperatingSystem.IsWindows())
        {
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "verapdf"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "veraPDF"));
        }
        foreach (var d in dirs.Where(x => !string.IsNullOrWhiteSpace(x)))
            foreach (var n in names)
                if (File.Exists(Path.Combine(d.Trim(), n))) return Path.Combine(d.Trim(), n);
        return null;
    }

    private static void RunVeraPdf(string exe, string path, PdfALevel level, PdfAValidation v)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "--format", "text", "--flavour", level.VeraFlavour(), path }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(180_000)) { try { p.Kill(true); } catch { } return; }
            v.ExternalValidator = "veraPDF";
            v.ExternalReport = output.Trim();
            if (output.Contains("PASS ")) v.ExternalPassed = true;
            else if (output.Contains("FAIL ")) v.ExternalPassed = false;
        }
        catch { /* veraPDF failed to run: internal checks stand alone, and the verdict says so */ }
    }
}
