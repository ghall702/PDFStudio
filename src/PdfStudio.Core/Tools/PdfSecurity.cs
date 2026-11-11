using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace PdfStudio.Core.Tools;

public sealed record PdfMetadata
{
    public string? Title { get; init; }
    public string? Author { get; init; }
    public string? Subject { get; init; }
    public string? Keywords { get; init; }
    public string? Creator { get; init; }
    public string? Producer { get; init; }
    public DateTime? Created { get; init; }
    public DateTime? Modified { get; init; }
}

public sealed record PasswordOptions
{
    public string? OpenPassword { get; init; }
    public string? OwnerPassword { get; init; }
    public bool AllowPrinting { get; init; } = true;
    public bool AllowCopying { get; init; } = true;
    public bool AllowEditing { get; init; } = false;
    public bool AllowAnnotations { get; init; } = true;
    public bool AllowFormFilling { get; init; } = true;
}

/// <summary>
/// Encryption and document-information editing (PDFium cannot write either). Uses PDFsharp on a saved file and
/// always writes to a new file/atomic replace. AES-256 is used for passwords.
/// </summary>
public static class PdfSecurity
{
    public static void SetPassword(string inputPath, string outputPath, PasswordOptions o, string? currentPassword = null)
    {
        Rewrite(inputPath, outputPath, currentPassword, doc =>
        {
            var sec = doc.SecuritySettings;
            if (!string.IsNullOrEmpty(o.OpenPassword)) sec.UserPassword = o.OpenPassword;
            sec.OwnerPassword = string.IsNullOrEmpty(o.OwnerPassword) ? (o.OpenPassword ?? "") + "-owner-" + Guid.NewGuid().ToString("N")[..8] : o.OwnerPassword;
            sec.PermitPrint = o.AllowPrinting;
            sec.PermitFullQualityPrint = o.AllowPrinting;
            sec.PermitExtractContent = o.AllowCopying;
            sec.PermitModifyDocument = o.AllowEditing;
            sec.PermitAssembleDocument = o.AllowEditing;
            sec.PermitAnnotations = o.AllowAnnotations;
            sec.PermitFormsFill = o.AllowFormFilling;
            doc.SecurityHandler.SetEncryptionToV5();
        });
    }

    public static PdfMetadata ReadMetadata(string path, string? password = null)
    {
        using var doc = password == null ? PdfReader.Open(path, PdfDocumentOpenMode.InformationOnly) : PdfReader.Open(path, password, PdfDocumentOpenMode.InformationOnly);
        var i = doc.Info;
        return new PdfMetadata
        {
            Title = i.Title, Author = i.Author, Subject = i.Subject, Keywords = i.Keywords, Creator = i.Creator, Producer = i.Producer,
            Created = i.CreationDate == DateTime.MinValue ? null : i.CreationDate,
            Modified = i.ModificationDate == DateTime.MinValue ? null : i.ModificationDate,
        };
    }

    public static void WriteMetadata(string inputPath, string outputPath, PdfMetadata m, string? password = null)
    {
        Rewrite(inputPath, outputPath, password, doc =>
        {
            doc.Info.Title = m.Title ?? "";
            doc.Info.Author = m.Author ?? "";
            doc.Info.Subject = m.Subject ?? "";
            doc.Info.Keywords = m.Keywords ?? "";
            if (m.Creator != null) doc.Info.Creator = m.Creator;
            doc.Info.ModificationDate = DateTime.Now;
        });
    }

    /// <summary>Removes the Info dictionary values and the XMP metadata stream.</summary>
    public static void StripMetadata(string path, string? password = null)
    {
        Rewrite(path, path, password, doc =>
        {
            foreach (var key in doc.Info.Elements.Keys.ToList()) doc.Info.Elements.Remove(key);
            doc.Internals.Catalog.Elements.Remove("/Metadata");
        });
    }

    private static void Rewrite(string inputPath, string outputPath, string? password, Action<PdfDocument> change)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var doc = password == null ? PdfReader.Open(inputPath, PdfDocumentOpenMode.Modify) : PdfReader.Open(inputPath, password, PdfDocumentOpenMode.Modify))
            {
                change(doc);
                doc.Save(tmp);
            }
            if (File.Exists(outputPath)) File.Replace(tmp, outputPath, null, true); else File.Move(tmp, outputPath);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
