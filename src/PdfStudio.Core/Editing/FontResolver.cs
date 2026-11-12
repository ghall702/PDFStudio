using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace PdfStudio.Core.Editing;

/// <summary>A font face installed on the system (TrueType/OpenType file), indexed by its 'name' table.</summary>
public sealed record SystemFontFace(string Family, string SubFamily, string FullName, string PostScriptName, string FilePath, bool Bold, bool Italic, bool Embeddable = true);

/// <summary>
/// Finds installed fonts that match a PDF font, for editing text whose original (often subset-embedded) font lacks
/// the glyphs the user typed. Reads only the 'name' and 'OS/2' tables of each font file, lazily, once per process.
/// </summary>
public static partial class FontResolver
{
    private static readonly Lazy<IReadOnlyList<SystemFontFace>> Faces = new(ScanSystemFonts, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentDictionary<string, byte[]> FileCache = new();

    public static IReadOnlyList<SystemFontFace> InstalledFaces => Faces.Value;

    public static IEnumerable<string> FamilyNames => Faces.Value.Select(f => f.Family).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> FontDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts"; yield return "/Library/Fonts";
        }
        else
        {
            yield return "/usr/share/fonts"; yield return "/usr/local/share/fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts");
        }
    }

    private static IReadOnlyList<SystemFontFace> ScanSystemFonts()
    {
        var list = new List<SystemFontFace>();
        foreach (var dir in FontDirectories())
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories); } catch { continue; }
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".ttf" or ".otf")) continue;
                // Fonts whose licence forbids embedding (OS/2 fsType “restricted licence”, or bitmap-only) are never
                // offered: editing embeds a subset of the chosen font into the user's PDF.
                try { var face = ReadFace(f); if (face != null && face.Embeddable) list.Add(face); } catch { }
            }
        }
        return list;
    }

    /// <summary>Parses the sfnt 'name' (and 'OS/2' weight/selection) tables of one font file.</summary>
    public static SystemFontFace? ReadFace(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> head = stackalloc byte[12];
        if (fs.Read(head) != 12) return null;
        uint tag = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (tag != 0x00010000 && tag != 0x4F54544F /*OTTO*/ && tag != 0x74727565 /*true*/) return null;
        int numTables = BinaryPrimitives.ReadUInt16BigEndian(head[4..]);
        var dir = new byte[numTables * 16];
        fs.ReadExactly(dir);
        long nameOff = -1, nameLen = 0, os2Off = -1;
        for (int i = 0; i < numTables; i++)
        {
            var t = Encoding.ASCII.GetString(dir, i * 16, 4);
            long off = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(i * 16 + 8));
            long len = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(i * 16 + 12));
            if (t == "name") { nameOff = off; nameLen = len; }
            else if (t == "OS/2") os2Off = off;
        }
        if (nameOff < 0 || nameLen > 1 << 20) return null;
        var name = new byte[nameLen];
        fs.Position = nameOff; fs.ReadExactly(name);
        int count = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(2));
        int strOff = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(4));
        var names = new Dictionary<int, string>();
        for (int i = 0; i < count; i++)
        {
            var r = name.AsSpan(6 + i * 12, 12);
            int platform = BinaryPrimitives.ReadUInt16BigEndian(r), encoding = BinaryPrimitives.ReadUInt16BigEndian(r[2..]),
                lang = BinaryPrimitives.ReadUInt16BigEndian(r[4..]), id = BinaryPrimitives.ReadUInt16BigEndian(r[6..]),
                len = BinaryPrimitives.ReadUInt16BigEndian(r[8..]), off = BinaryPrimitives.ReadUInt16BigEndian(r[10..]);
            if (id is not (1 or 2 or 4 or 6 or 16 or 17)) continue;
            if (strOff + off + len > name.Length) continue;
            string? s = null;
            if (platform == 3 && (encoding == 1 || encoding == 0) && (lang == 0x409 || !names.ContainsKey(id)))
                s = Encoding.BigEndianUnicode.GetString(name, strOff + off, len);
            else if (platform == 1 && encoding == 0 && !names.ContainsKey(id))
                s = Encoding.Latin1.GetString(name, strOff + off, len);
            if (s != null && (platform == 3 && lang == 0x409 || !names.ContainsKey(id))) names[id] = s;
        }
        string family = names.GetValueOrDefault(16) ?? names.GetValueOrDefault(1) ?? Path.GetFileNameWithoutExtension(path);
        string sub = names.GetValueOrDefault(17) ?? names.GetValueOrDefault(2) ?? "Regular";
        bool bold = sub.Contains("Bold", StringComparison.OrdinalIgnoreCase) || sub.Contains("Black", StringComparison.OrdinalIgnoreCase) || sub.Contains("Heavy", StringComparison.OrdinalIgnoreCase);
        bool italic = sub.Contains("Italic", StringComparison.OrdinalIgnoreCase) || sub.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        bool embeddable = true;
        if (os2Off > 0)
        {
            var os2 = new byte[64];
            fs.Position = os2Off;
            if (fs.Read(os2) >= 64)
            {
                int weight = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(4));
                int fsSel = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(62));
                int fsType = BinaryPrimitives.ReadUInt16BigEndian(os2.AsSpan(8));
                embeddable = (fsType & 0x000F) != 0x0002 && (fsType & 0x0200) == 0;
                bold |= weight >= 600 || (fsSel & 0x20) != 0;
                italic |= (fsSel & 0x01) != 0;
            }
        }
        return new SystemFontFace(family, sub, names.GetValueOrDefault(4) ?? family, names.GetValueOrDefault(6) ?? "", path, bold, italic, embeddable);
    }

    [GeneratedRegex("^[A-Z]{6}\\+")] private static partial Regex SubsetPrefix();
    [GeneratedRegex("(PSMT|PS|MT|Std|LT|-?Roman)$")] private static partial Regex VendorSuffix();

    /// <summary>"ABCDEF+TimesNewRomanPS-BoldItalicMT" → ("Times New Roman", bold, italic).</summary>
    public static (string family, bool bold, bool italic) ParsePdfFontName(string baseFont, string? familyHint = null)
    {
        var name = SubsetPrefix().Replace(baseFont ?? "", "");
        string style = "";
        int sep = name.IndexOfAny(new[] { '-', ',' });
        string fam = sep > 0 ? name[..sep] : name;
        if (sep > 0) style = name[(sep + 1)..];
        foreach (var w in new[] { "BoldItalic", "BoldOblique", "Bold", "Italic", "Oblique", "Semibold", "SemiBold", "Black", "Medium", "Light" })
        {
            if (sep < 0 && fam.EndsWith(w, StringComparison.Ordinal) && fam.Length > w.Length) { style = w + style; fam = fam[..^w.Length]; }
        }
        fam = VendorSuffix().Replace(fam, "");
        if (!string.IsNullOrWhiteSpace(familyHint))
        {
            var hint = SubsetPrefix().Replace(familyHint, "");
            if (!hint.Contains('+')) fam = hint;
        }
        fam = SplitCamel(fam);
        bool bold = style.Contains("Bold", StringComparison.OrdinalIgnoreCase) || style.Contains("Black", StringComparison.OrdinalIgnoreCase) || style.Contains("Semibold", StringComparison.OrdinalIgnoreCase);
        bool italic = style.Contains("Italic", StringComparison.OrdinalIgnoreCase) || style.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        return (fam.Trim(), bold, italic);
    }

    private static string SplitCamel(string s)
    {
        if (s.Contains(' ') || s.Length < 4) return s;
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i]) && char.IsLower(s[i - 1])) sb.Append(' ');
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static string Key(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Best installed face for a family/style; null if the family isn't installed.</summary>
    public static SystemFontFace? Find(string family, bool bold, bool italic)
    {
        var k = Key(family);
        if (k.Length == 0) return null;
        var candidates = Faces.Value.Where(f => Key(f.Family) == k || Key(f.FullName) == k || Key(f.PostScriptName) == k).ToList();
        if (candidates.Count == 0)
            candidates = Faces.Value.Where(f => Key(f.Family).StartsWith(k, StringComparison.Ordinal) || k.StartsWith(Key(f.Family), StringComparison.Ordinal) && Key(f.Family).Length >= 4).ToList();
        if (candidates.Count == 0) return null;
        return candidates.OrderBy(f => (f.Bold == bold ? 0 : 2) + (f.Italic == italic ? 0 : 1))
                         .ThenBy(f => f.SubFamily.Length).First();
    }

    /// <summary>Generic replacements when the exact family isn't installed (metric-compatible first).</summary>
    public static SystemFontFace? FindSubstitute(string family, bool bold, bool italic, bool serif, bool mono)
    {
        string[] chain = mono ? new[] { "Consolas", "Courier New", "Liberation Mono", "DejaVu Sans Mono" }
            : serif ? new[] { "Times New Roman", "Liberation Serif", "Georgia", "Cambria", "DejaVu Serif" }
            : family.Contains("Calibri", StringComparison.OrdinalIgnoreCase) ? new[] { "Calibri", "Carlito", "Segoe UI", "Arial", "Liberation Sans" }
            : new[] { "Arial", "Liberation Sans", "Helvetica", "Segoe UI", "DejaVu Sans" };
        foreach (var c in chain) { var f = Find(c, bold, italic); if (f != null) return f; }
        return Faces.Value.FirstOrDefault();
    }

    public static byte[] ReadFile(SystemFontFace face) => FileCache.GetOrAdd(face.FilePath, File.ReadAllBytes);

    public static bool LooksSerif(string family) =>
        Regex.IsMatch(family, "Times|Serif|Georgia|Garamond|Cambria|Book|Minion|Palatino|Baskerville|Caslon|Roman|Century", RegexOptions.IgnoreCase)
        && !family.Contains("Sans", StringComparison.OrdinalIgnoreCase);

    public static bool LooksMono(string family) =>
        Regex.IsMatch(family, "Mono|Courier|Consol|Code|Typewriter", RegexOptions.IgnoreCase);

    /// <summary>PDF standard-14 name for a style (used when no system font is available; WinAnsi characters only).</summary>
    public static string StandardFontName(bool serif, bool mono, bool bold, bool italic)
    {
        if (mono) return bold && italic ? "Courier-BoldOblique" : bold ? "Courier-Bold" : italic ? "Courier-Oblique" : "Courier";
        if (serif) return bold && italic ? "Times-BoldItalic" : bold ? "Times-Bold" : italic ? "Times-Italic" : "Times-Roman";
        return bold && italic ? "Helvetica-BoldOblique" : bold ? "Helvetica-Bold" : italic ? "Helvetica-Oblique" : "Helvetica";
    }

    /// <summary>Installed families with large Unicode coverage, used when the matching font lacks a character.</summary>
    public static bool IsAscii(string s) => s.All(c => c is >= ' ' and <= '~' || c is '\n' or '\r' or '\t');

    public static readonly string[] WideCoverageFamilies =
        { "Segoe UI", "Segoe UI Symbol", "Arial Unicode MS", "DejaVu Sans", "Noto Sans", "FreeSans", "Segoe UI Emoji", "Noto Sans Symbols2", "FreeSerif" };

    /// <summary>Number of characters in <paramref name="text"/> the font file has no glyph for (-1 if unreadable).</summary>
    public static int CountMissingGlyphs(SystemFontFace face, string text)
    {
        if (text.Length == 0) return 0;
        try
        {
            using var tf = SkiaSharp.SKTypeface.FromFile(face.FilePath);
            if (tf == null) return -1;
            var glyphs = tf.GetGlyphs(text);
            return glyphs.Count(g => g == 0);
        }
        catch { return -1; }
    }

    /// <summary>The characters the font file has no glyph for, or null if the file can't be read.</summary>
    public static HashSet<char>? MissingGlyphs(SystemFontFace face, IReadOnlyCollection<char> chars)
    {
        if (chars.Count == 0) return new HashSet<char>();
        try
        {
            using var tf = SkiaSharp.SKTypeface.FromFile(face.FilePath);
            if (tf == null) return null;
            var list = chars.ToArray();
            var glyphs = tf.GetGlyphs(new string(list));
            var missing = new HashSet<char>();
            for (int i = 0; i < list.Length && i < glyphs.Length; i++) if (glyphs[i] == 0) missing.Add(list[i]);
            return missing;
        }
        catch { return null; }
    }

    public static bool IsWinAnsi(string text) => text.All(c => c < 0x80 || (c >= 0xA0 && c <= 0xFF) || "€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ".Contains(c));
}
