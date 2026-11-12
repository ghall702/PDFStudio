using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed unsafe partial class PdfDocument
{
    private readonly Dictionary<string, IntPtr> _fonts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IntPtr> _cidSystemFonts = new();

    /// <summary>
    /// True for installed fonts embedded as CID fonts. PDFium's generated ToUnicode map for these keeps the last
    /// character that maps to each glyph, so fonts whose space and no-break space share a glyph (Arial, Calibri, Times
    /// New Roman…) would extract spaces as U+00A0. Text in these fonts is therefore written word by word, with the space
    /// expressed as positioning (readers insert a normal space).
    /// </summary>
    internal bool IsCidSystemFont(IntPtr font) => _cidSystemFonts.Contains(font);

    /// <summary>
    /// Embeds an installed font once per document. <paramref name="simple"/> = a simple TrueType font with WinAnsi
    /// encoding (text extraction relies on the standard encoding, which every reader handles); otherwise a CID font with
    /// Identity-H encoding and a generated ToUnicode map, so any Unicode text works. Callers use simple fonts only for pure-ASCII
    /// text (PDFium's simple-font mode maps only ASCII correctly) and CID fonts for everything else.
    /// </summary>
    internal IntPtr GetOrLoadSystemFont(SystemFontFace face, bool simple = false)
    {
        var key = (simple ? "sys1:" : "sys:") + face.FilePath;
        if (_fonts.TryGetValue(key, out var f)) return f;
        var data = FontResolver.ReadFile(face);
        fixed (byte* p = data) f = FPDFText_LoadFont(_doc, p, (uint)data.Length, FontTrueType, simple ? 0 : 1);
        if (f != IntPtr.Zero) { _fonts[key] = f; if (!simple) _cidSystemFonts.Add(f); }
        return f;
    }

    internal IntPtr GetOrLoadStandardFont(string name)
    {
        var key = "std:" + name;
        if (_fonts.TryGetValue(key, out var f)) return f;
        var n = PdfStrings.Utf8Z(name);
        fixed (byte* p = n) f = FPDFText_LoadStandardFont(_doc, p);
        if (f != IntPtr.Zero) _fonts[key] = f;
        return f;
    }

    private void CloseFonts()
    {
        foreach (var f in _fonts.Values) FPDFFont_Close(f);
        _fonts.Clear();
        _cidSystemFonts.Clear();
    }
}
