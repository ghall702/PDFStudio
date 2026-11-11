using PdfStudio.Core.Editing;
using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed unsafe partial class PdfDocument
{
    private readonly Dictionary<string, IntPtr> _fonts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Embeds an installed font once per document (as a CID TrueType font, so any Unicode text works).</summary>
    internal IntPtr GetOrLoadSystemFont(SystemFontFace face)
    {
        var key = "sys:" + face.FilePath;
        if (_fonts.TryGetValue(key, out var f)) return f;
        var data = FontResolver.ReadFile(face);
        fixed (byte* p = data) f = FPDFText_LoadFont(_doc, p, (uint)data.Length, FontTrueType, 1);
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
