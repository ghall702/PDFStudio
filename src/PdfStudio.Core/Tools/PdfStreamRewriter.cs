using System.IO.Hashing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace PdfStudio.Core.Tools;

/// <summary>Object-level rewrite: swaps image XObject streams (matched by a hash of their stored bytes).</summary>
internal static class PdfStreamRewriter
{
    public static int ReplaceImages(string input, string output, string? password, IReadOnlyDictionary<ulong, ImageReplacement> map, bool stripMetadata, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        int replaced = 0;
        try
        {
            using (var doc = password == null ? PdfReader.Open(input, PdfDocumentOpenMode.Modify) : PdfReader.Open(input, password, PdfDocumentOpenMode.Modify))
            {
                foreach (var obj in doc.Internals.GetAllObjects())
                {
                    ct.ThrowIfCancellationRequested();
                    if (obj is not PdfDictionary dict || dict.Stream == null) continue;
                    if (dict.Elements.GetName("/Subtype") != "/Image") continue;
                    if (dict.Elements.GetBoolean("/ImageMask") || dict.Elements["/Mask"] is PdfArray) continue; // stencil / colour-key masks
                    var raw = dict.Stream.Value;
                    if (raw == null || raw.Length == 0) continue;
                    if (!map.TryGetValue(XxHash64.HashToUInt64(raw), out var rep)) continue;
                    dict.Stream.Value = rep.Jpeg;
                    dict.Elements.SetName("/Filter", "/DCTDecode");
                    dict.Elements.Remove("/DecodeParms");
                    dict.Elements.Remove("/Decode");
                    dict.Elements.SetInteger("/Width", rep.Width);
                    dict.Elements.SetInteger("/Height", rep.Height);
                    dict.Elements.SetInteger("/BitsPerComponent", 8);
                    dict.Elements.SetName("/ColorSpace", rep.Gray ? "/DeviceGray" : "/DeviceRGB");
                    dict.Elements.SetInteger("/Length", rep.Jpeg.Length);
                    replaced++;
                }
                if (stripMetadata)
                {
                    foreach (var key in doc.Info.Elements.Keys.ToList()) doc.Info.Elements.Remove(key);
                    doc.Internals.Catalog.Elements.Remove("/Metadata");
                }
                doc.Options.CompressContentStreams = true;
                doc.Options.NoCompression = false;
                doc.Save(tmp);
            }
            if (File.Exists(output)) File.Replace(tmp, output, null, true); else File.Move(tmp, output);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        return replaced;
    }
}
