using System.Text.RegularExpressions;
using DownloadDock.Integration;

namespace FinderForWindows.Integration;

/// <summary>Validation and naming rules shared by Finder (server) and clients. Pure logic, unit-tested.</summary>
public static partial class PickerRules
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex PickerIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,16}(\.[A-Za-z0-9_-]{1,16}){0,2}$")]
    private static partial Regex ExtensionPattern();

    public static bool IsValidPickerId(string? id) => id is not null && PickerIdPattern().IsMatch(id);

    public static bool IsValidExtension(string ext, bool allowWildcard = true)
        => (allowWildcard && ext == "*") || ExtensionPattern().IsMatch(ext);

    /// <summary>
    /// Returns null when the request is valid, otherwise (error code, message) with an IntegrationErrorCodes value.
    /// </summary>
    public static (string Code, string Message)? Validate(PickerKind kind, PickerRequest r)
    {
        static (string, string) Arg(string m) => (IntegrationErrorCodes.InvalidArgument, m);
        if (r.PickerId is not null && !IsValidPickerId(r.PickerId)) return Arg("pickerId must be 1–64 letters, digits, '.', '-' or '_'.");
        if (r.Title is { Length: > 200 }) return Arg("title is longer than 200 characters.");
        if (r.ConfirmLabel is { Length: > 40 }) return Arg("confirmLabel is longer than 40 characters.");
        if (r.OwnerWindow < 0) return Arg("ownerWindow must be a window handle or 0.");
        if (r.InitialFolder is { Length: > 0 } folder && PathRules.Validate(folder) is { } why)
            return (IntegrationErrorCodes.InvalidPath, "initialFolder: " + why);
        var filters = r.Filters ?? new List<FileTypeFilter>();
        if (filters.Count > FilePickerApi.MaxFilters) return Arg($"At most {FilePickerApi.MaxFilters} filters are allowed.");
        foreach (var f in filters)
        {
            if (f is null) return Arg("A filter is null.");
            if (string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 100) return Arg("Each filter needs a name of 1–100 characters.");
            if (f.Extensions is null || f.Extensions.Count == 0 || f.Extensions.Count > FilePickerApi.MaxExtensionsPerFilter)
                return Arg($"Filter \"{f.Name}\" needs 1–{FilePickerApi.MaxExtensionsPerFilter} extensions.");
            foreach (var e in f.Extensions)
                if (e is null || !IsValidExtension(e)) return Arg($"Filter \"{f.Name}\" has an invalid extension \"{e}\" (use \"pdf\", \"tar.gz\" or \"*\").");
        }
        if (r.FilterIndex < 0 || (filters.Count > 0 ? r.FilterIndex >= filters.Count : r.FilterIndex != 0))
            return Arg("filterIndex is out of range.");
        if (r is SaveFileRequest s)
        {
            if (s.SuggestedName is { Length: > 0 } name && ValidateFileName(name) is { } bad) return Arg("suggestedName: " + bad);
            if (s.DefaultExtension is { Length: > 0 } de && !IsValidExtension(de.TrimStart('.'), allowWildcard: false))
                return Arg("defaultExtension is invalid.");
        }
        _ = kind;
        return null;
    }

    /// <summary>True when a file name is selectable under the filter.</summary>
    public static bool Matches(string fileName, FileTypeFilter? filter)
    {
        if (filter is null || filter.AllowsAll) return true;
        foreach (var e in filter.Extensions)
            if (fileName.EndsWith("." + e, StringComparison.OrdinalIgnoreCase) && fileName.Length > e.Length + 1) return true;
        return false;
    }

    /// <summary>Null when the name is a valid single file name, otherwise a user-facing reason.</summary>
    public static string? ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "A name is required.";
        if (name.Length > 255) return "The name is too long.";
        if (name.IndexOfAny(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' }) >= 0) return "Names can't contain \\ / : * ? \" < > |";
        if (name.Any(c => c < 32)) return "Names can't contain control characters.";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "Names can't end with a full stop or a space.";
        if (name is "." or "..") return "That name is reserved.";
        if (Reserved.Contains(name.Split('.')[0].TrimEnd())) return $"\"{name.Split('.')[0]}\" is reserved by Windows.";
        return null;
    }

    /// <summary>
    /// The name to save under: the typed name, plus the default extension (or the filter's first concrete one) when
    /// the typed name has none.
    /// </summary>
    public static string ResolveSaveName(string typed, FileTypeFilter? filter, string? defaultExtension)
    {
        var name = typed.Trim();
        if (HasExtension(name)) return name;
        var ext = !string.IsNullOrEmpty(defaultExtension) ? defaultExtension.TrimStart('.')
            : filter?.Extensions.FirstOrDefault(e => e != "*");
        return string.IsNullOrEmpty(ext) ? name : name + "." + ext;
    }

    public static bool HasExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1;
    }

    /// <summary>"Untitled.pdf" when no name was suggested.</summary>
    public static string DefaultSaveName(SaveFileRequest r)
    {
        if (!string.IsNullOrWhiteSpace(r.SuggestedName)) return r.SuggestedName!;
        var filter = r.Filters is { Count: > 0 } f ? f[Math.Clamp(r.FilterIndex, 0, f.Count - 1)] : null;
        return ResolveSaveName("Untitled", filter, r.DefaultExtension);
    }

    public static string DefaultTitle(PickerKind kind) => kind switch { PickerKind.Open => "Open", PickerKind.Save => "Save", _ => "Choose a Folder" };

    public static string DefaultConfirmLabel(PickerKind kind) => kind switch { PickerKind.Open => "Open", PickerKind.Save => "Save", _ => "Choose" };
}
