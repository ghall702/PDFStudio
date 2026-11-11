namespace FinderForWindows.Integration;

/// <summary>Command names of the File Picker API (also the capability names advertised in system.hello).</summary>
public static class FilePickerCommands
{
    public const string PickOpenFile = "finder.pickOpenFile";
    public const string PickSaveFile = "finder.pickSaveFile";
    public const string PickFolder = "finder.pickFolder";
    public const string CancelPicker = "finder.cancelPicker";

    public static readonly IReadOnlyList<string> All = new[] { PickOpenFile, PickSaveFile, PickFolder, CancelPicker };
}

/// <summary>Constants of File Picker API 1.</summary>
public static class FilePickerApi
{
    public const int Version = 1;

    /// <summary>How long Finder lets a single picker request run (users take their time).</summary>
    public static readonly TimeSpan MaxPickerDuration = TimeSpan.FromHours(12);

    public const int MaxFilters = 32;
    public const int MaxExtensionsPerFilter = 64;
    public const int MaxConcurrentPickers = 8;
}

public static class PickerStatus
{
    public const string Selected = "selected";
    public const string Cancelled = "cancelled";
}

public enum PickerKind
{
    Open,
    Save,
    Folder,
}
