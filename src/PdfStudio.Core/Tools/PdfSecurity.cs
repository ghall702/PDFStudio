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

    /// <summary>
    /// Removes password protection from a document the user is authorised to change. Requires the document's open
    /// password (or owner password); nothing is guessed or bypassed. Throws if the password is wrong.
    /// </summary>
    public static void RemovePassword(string inputPath, string outputPath, string password)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Enter the document's password.");
        PdfDocument doc;
        try { doc = PdfReader.Open(inputPath, password, PdfDocumentOpenMode.Modify); }
        catch (PdfReaderException ex) when (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("owner", StringComparison.OrdinalIgnoreCase))
        { throw new UnauthorizedAccessException(ex.Message.Contains("owner", StringComparison.OrdinalIgnoreCase) ? "This password opens the document but doesn't permit removing its protection. Enter the owner (permissions) password." : "The password is incorrect.", ex); }
        using (doc)
        {
            var tmp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            try
            {
                doc.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
                doc.Save(tmp);
                File.Move(tmp, outputPath, true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }

    /// <summary>Whether a file is password-protected or restricted (cheap: reads only the trailer via PDFium).</summary>
    public static bool IsProtected(string path)
    {
        try { using var d = Documents.PdfDocument.Open(path); return d.IsEncrypted; }
        catch (Documents.PdfPasswordRequiredException) { return true; }
    }

    /// <summary>Reads the Info dictionary through PDFium (no second parse of the file; fine for very large PDFs).</summary>
    public static PdfMetadata ReadMetadata(Documents.PdfDocument doc)
    {
        string? T(string tag) { var v = doc.GetMetaText(tag); return string.IsNullOrEmpty(v) ? null : v; }
        return new PdfMetadata
        {
            Title = T("Title"), Author = T("Author"), Subject = T("Subject"), Keywords = T("Keywords"), Creator = T("Creator"), Producer = T("Producer"),
            Created = ParsePdfDate(T("CreationDate")), Modified = ParsePdfDate(T("ModDate")),
        };
    }

    /// <summary>Parses a PDF date string such as <c>D:20240131093000+01'00'</c>.</summary>
    public static DateTime? ParsePdfDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith("D:", StringComparison.Ordinal)) s = s[2..];
        var digits = new string(s.TakeWhile(char.IsDigit).ToArray());
        if (digits.Length < 4) return null;
        int Part(int start, int len, int def) => digits.Length >= start + len && int.TryParse(digits.AsSpan(start, len), out var v) ? v : def;
        try
        {
            var local = new DateTime(Part(0, 4, 1), Math.Clamp(Part(4, 2, 1), 1, 12), Math.Clamp(Part(6, 2, 1), 1, 31), Math.Min(Part(8, 2, 0), 23), Math.Min(Part(10, 2, 0), 59), Math.Min(Part(12, 2, 0), 59));
            var rest = s[digits.Length..];
            if (rest.Length == 0) return local;
            if (rest[0] == 'Z') return DateTime.SpecifyKind(local, DateTimeKind.Utc).ToLocalTime();
            if (rest[0] is '+' or '-')
            {
                var tz = new string(rest[1..].Where(char.IsDigit).ToArray());
                int h = tz.Length >= 2 ? int.Parse(tz[..2]) : 0, m = tz.Length >= 4 ? int.Parse(tz[2..4]) : 0;
                var offset = new TimeSpan(h, m, 0) * (rest[0] == '-' ? -1 : 1);
                return new DateTimeOffset(local, offset).LocalDateTime;
            }
            return local;
        }
        catch (ArgumentOutOfRangeException) { return null; }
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
