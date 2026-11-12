using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed unsafe partial class PdfDocument
{
    private readonly Dictionary<string, IntPtr> _fonts = new(StringComparer.OrdinalIgnoreCase);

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
        if (f != IntPtr.Zero) _fonts[key] = f;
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
    }
}
