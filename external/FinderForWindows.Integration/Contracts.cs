namespace FinderForWindows.Integration;

/// <summary>A file type choice: "PDF documents" → ["pdf"]. "*" means all files.</summary>
public sealed class FileTypeFilter
{
    public string Name { get; set; } = "";
    public List<string> Extensions { get; set; } = new();

    public static FileTypeFilter Create(string name, params string[] extensions)
        => new() { Name = name, Extensions = extensions.Select(Normalize).ToList() };

    /// <summary>"*.pdf", ".pdf", "PDF" → "PDF"/"pdf" (case kept); "*", "*.*" → "*".</summary>
    private static string Normalize(string e)
    {
        var t = e.Trim().TrimStart('*').TrimStart('.');
        return t.Length == 0 || t == "*" ? "*" : t;
    }

    public static FileTypeFilter AllFiles => new() { Name = "All files", Extensions = { "*" } };

    public bool AllowsAll => Extensions.Any(e => e == "*");

    public override string ToString() => AllowsAll ? Name : $"{Name} ({string.Join(", ", Extensions.Select(e => "." + e))})";
}

/// <summary>Fields shared by every pick request (wire contract, camelCase JSON).</summary>
public class PickerRequest
{
    public string? PickerId { get; set; }
    /// <summary>The caller's top-level window handle (HWND) as an integer; 0 = no owner.</summary>
    public long OwnerWindow { get; set; }
    public bool Modal { get; set; } = true;
    public string? Title { get; set; }
    public string? ConfirmLabel { get; set; }
    public string? InitialFolder { get; set; }
    public List<FileTypeFilter>? Filters { get; set; }
    public int FilterIndex { get; set; }
}

public sealed class OpenFileRequest : PickerRequest
{
    public bool AllowMultiple { get; set; }
}

public sealed class SaveFileRequest : PickerRequest
{
    public string? SuggestedName { get; set; }
    public string? DefaultExtension { get; set; }
    public bool OverwritePrompt { get; set; } = true;
}

public sealed class PickFolderRequest : PickerRequest
{
}

public sealed class CancelPickerRequest
{
    public string PickerId { get; set; } = "";
}

public sealed class CancelPickerResult
{
    public bool Cancelled { get; set; }
}

/// <summary>One chosen item with metadata (never contents).</summary>
public sealed class PickedItem
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDirectory { get; set; }
    public bool Exists { get; set; }
    public long? Size { get; set; }
    public DateTimeOffset? Modified { get; set; }
    public bool IsOnlineOnly { get; set; }
}

/// <summary>The response of a pick command.</summary>
public sealed class PickerResult
{
    public int ApiVersion { get; set; } = FilePickerApi.Version;
    public string Status { get; set; } = PickerStatus.Cancelled;
    public List<string> Paths { get; set; } = new();
    public List<PickedItem> Items { get; set; } = new();
    public int FilterIndex { get; set; }
    public bool ReplaceConfirmed { get; set; }

    public static PickerResult Cancelled(int filterIndex = 0) => new() { Status = PickerStatus.Cancelled, FilterIndex = filterIndex };
}
