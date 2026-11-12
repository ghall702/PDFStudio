using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using DownloadDock.Integration;
using FinderForWindows.Integration;
using PdfStudio.Core.Services;

namespace PdfStudio.Services;

/// <summary>A file-type filter in our own terms (mapped to Finder's FileTypeFilter / the native dialog).</summary>
public sealed record FileFilter(string Name, params string[] Extensions)
{
    public static readonly FileFilter Pdf = new("PDF documents", "pdf");
    public static readonly FileFilter All = new("All files", "*");
    public static readonly FileFilter Images = new("Images", "png", "jpg", "jpeg", "tif", "tiff", "bmp", "gif", "webp", "heic");
    public static readonly FileFilter Word = new("Word documents", "docx");
    public static readonly FileFilter Excel = new("Excel workbooks", "xlsx");
    public static readonly FileFilter PowerPoint = new("PowerPoint presentations", "pptx");
    public static readonly FileFilter PowerPointTemplates = new("PowerPoint templates", "pptx", "potx");
    public static readonly FileFilter Text = new("Text files", "txt");
    public static readonly FileFilter Zip = new("ZIP archives", "zip");
    public static readonly FileFilter Office = new("Office documents", "doc", "docx", "rtf", "odt", "txt", "xls", "xlsx", "csv", "ods", "ppt", "pptx", "odp");
}

/// <summary>
/// Open / Save As / Choose Folder through Finder for Windows (File Picker API 1) when the integration is enabled,
/// with automatic fallback to the standard Windows dialogs. Finder only returns paths; PDF Studio does all file I/O.
/// </summary>
public sealed class FileDialogService : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private FinderFilePicker? _picker;
    private bool _picker_StartFinder;

    public FileDialogService(AppSettings settings) => _settings = settings;

    private FinderFilePicker Picker
    {
        get
        {
            if (_picker == null || _picker_StartFinder != _settings.StartFinderIfNeeded)
            {
                _picker = new FinderFilePicker(new FinderFilePickerOptions
                {
                    ClientName = "PDFStudio", ClientVersion = "1.0", Fallback = PickerFallback.NativeDialog, StartFinderIfNeeded = _settings.StartFinderIfNeeded,
                });
                _picker_StartFinder = _settings.StartFinderIfNeeded;
            }
            return _picker;
        }
    }

    public string LastSource { get; private set; } = "";

    private static IntPtr Owner(Window? w) => w == null ? IntPtr.Zero : new WindowInteropHelper(w).Handle;
    private static IEnumerable<FileTypeFilter> Map(IEnumerable<FileFilter> filters) => filters.Select(f => FileTypeFilter.Create(f.Name, f.Extensions));

    public async Task<string[]> OpenAsync(Window? owner, string title, bool multiple, params FileFilter[] filters)
    {
        if (filters.Length == 0) filters = new[] { FileFilter.Pdf, FileFilter.All };
        if (_settings.UseFinder)
        {
            var o = new OpenFileOptions { OwnerWindow = Owner(owner), Title = title, AllowMultiple = multiple };
            o.Filters.AddRange(Map(filters));
            var r = await Picker.OpenFileAsync(o);
            LastSource = r.Source.ToString();
            return r.IsSelected ? r.Paths.ToArray() : Array.Empty<string>();
        }
        var req = new OpenFileRequest { OwnerWindow = Owner(owner).ToInt64(), Title = title, AllowMultiple = multiple, Filters = Map(filters).ToList() };
        var nr = await NativeFileDialog.ShowAsync(PickerKind.Open, req);
        LastSource = "NativeDialog";
        return nr.Status == PickerStatus.Selected ? nr.Paths.ToArray() : Array.Empty<string>();
    }

    public async Task<string?> SaveAsync(Window? owner, string title, string suggestedName, string? initialFolder, params FileFilter[] filters)
    {
        if (filters.Length == 0) filters = new[] { FileFilter.Pdf };
        if (_settings.UseFinder)
        {
            var o = new SaveFileOptions { OwnerWindow = Owner(owner), Title = title, SuggestedName = suggestedName, InitialFolder = ValidFolder(initialFolder), OverwritePrompt = true };
            o.Filters.AddRange(Map(filters));
            var r = await Picker.SaveFileAsync(o);
            LastSource = r.Source.ToString();
            return r.IsSelected ? r.Paths[0] : null;
        }
        var req = new SaveFileRequest { OwnerWindow = Owner(owner).ToInt64(), Title = title, SuggestedName = suggestedName, InitialFolder = ValidFolder(initialFolder), Filters = Map(filters).ToList(), OverwritePrompt = true };
        var nr = await NativeFileDialog.ShowAsync(PickerKind.Save, req);
        LastSource = "NativeDialog";
        return nr.Status == PickerStatus.Selected ? nr.Paths[0] : null;
    }

    public async Task<string?> PickFolderAsync(Window? owner, string title, string? initialFolder = null)
    {
        if (_settings.UseFinder)
        {
            var r = await Picker.PickFolderAsync(new PickFolderOptions { OwnerWindow = Owner(owner), Title = title, InitialFolder = ValidFolder(initialFolder) });
            LastSource = r.Source.ToString();
            return r.IsSelected ? r.Paths[0] : null;
        }
        var nr = await NativeFileDialog.ShowAsync(PickerKind.Folder, new PickFolderRequest { OwnerWindow = Owner(owner).ToInt64(), Title = title, InitialFolder = ValidFolder(initialFolder) });
        LastSource = "NativeDialog";
        return nr.Status == PickerStatus.Selected ? nr.Paths[0] : null;
    }

    private static string? ValidFolder(string? f) => f != null && Directory.Exists(f) && PathRules.IsValidAbsolutePath(f) ? f : null;

    public async ValueTask DisposeAsync() { if (_picker != null) await _picker.DisposeAsync(); }
}

/// <summary>
/// "Show in Finder", "Open folder in Finder" and export notifications over Finder's IPC pipe (resilient client:
/// reconnects if Finder starts later or restarts). Fallbacks: Finder command line (only from the registered path,
/// only if it allows launching) → File Explorer. Never shows repeated warnings.
/// </summary>
public sealed class FinderService : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private ResilientIntegrationClient? _client;

    public FinderService(AppSettings settings) => _settings = settings;

    public bool IsInstalled => AppRegistrationStore.ReadFinder() is not null;
    public bool Enabled => _settings.UseFinder;
    public bool Connected => _client?.IsConnected == true;
    public string Label => Enabled && IsInstalled ? "Finder" : "File Explorer";

    /// <summary>Starts the background connection (cheap; no thread is busy while idle).</summary>
    public void Start()
    {
        if (!Enabled || _client != null) return;
        _client = new ResilientIntegrationClient(new IntegrationClientOptions
        {
            PipeName = IntegrationEndpoints.FinderPipeName(), ClientName = "PDFStudio", ClientVersion = "1.0",
        });
        _client.Start();
    }

    public async Task StopAsync() { if (_client != null) { await _client.DisposeAsync(); _client = null; } }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    public async Task RevealAsync(string path)
    {
        if (Enabled && IsInstalled)
        {
            Start();
            try
            {
                if (_client!.Supports(IntegrationCapabilities.RevealFile) && PathRules.IsValidAbsolutePath(path))
                {
                    AllowSetForegroundWindow(_client.Server!.ProcessId);
                    var r = await _client.SendAsync<FinderOpenResult>(IntegrationCommands.RevealFile, new RevealFileRequest { Path = path }, TimeSpan.FromSeconds(3));
                    if (r?.State == "selected") return;
                }
            }
            catch (IntegrationException) { }
            if (TryCommandLine("--reveal", path)) return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    public async Task OpenFolderAsync(string folder)
    {
        if (Enabled && IsInstalled)
        {
            Start();
            try
            {
                if (_client!.Supports(IntegrationCapabilities.OpenFolder) && PathRules.IsValidAbsolutePath(folder))
                {
                    AllowSetForegroundWindow(_client.Server!.ProcessId);
                    var r = await _client.SendAsync<FinderOpenResult>(IntegrationCommands.OpenFolder, new OpenFolderRequest { Path = folder }, TimeSpan.FromSeconds(3));
                    if (r != null) return;
                }
            }
            catch (IntegrationException) { }
            if (TryCommandLine("--open-folder", folder)) return;
        }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    /// <summary>Tells Finder new files exist (refreshes/highlights open views; never steals focus). Best effort.</summary>
    public async Task NotifyExportedAsync(IEnumerable<string> paths)
    {
        paths = paths.ToList();
        if (_settings.ApplyFinderTags && !string.IsNullOrWhiteSpace(_settings.ExportTag))
            foreach (var p in paths.Where(File.Exists))
                try { WriteTags(p, ReadTags(p).Append(_settings.ExportTag).Distinct(StringComparer.OrdinalIgnoreCase)); } catch { }
        if (!Enabled || !_settings.NotifyFinderAfterExport || !IsInstalled) return;
        Start();
        try
        {
            if (_client?.Supports(IntegrationCapabilities.FilesReceived) != true) return;
            var files = paths.Where(PathRules.IsValidAbsolutePath).Take(IntegrationProtocol.MaxFilesPerNotification)
                             .Select(p => new ReceivedFile { Path = p, Kind = "export", Size = File.Exists(p) ? new FileInfo(p).Length : null }).ToList();
            if (files.Count == 0) return;
            await _client.SendAsync<FilesReceivedResult>(IntegrationCommands.FilesReceived, new FilesReceivedRequest { Files = files, Highlight = true }, TimeSpan.FromSeconds(3));
        }
        catch { }
    }

    private static bool TryCommandLine(string verb, string path)
    {
        var reg = AppRegistrationStore.ReadFinder();
        if (reg == null || !reg.AllowLaunchByPeer || !AppRegistrationStore.IsAcceptableExecutable(reg.ExecutablePath)) return false;
        try
        {
            var psi = new ProcessStartInfo(reg.ExecutablePath) { UseShellExecute = false };
            psi.ArgumentList.Add(verb); psi.ArgumentList.Add(path);
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    // ---- Finder colour tags (NTFS stream "FinderForWindows.Tags"), keeping the last-write time ----

    public static IReadOnlyList<string> ReadTags(string path)
    {
        try
        {
            var s = path + ":FinderForWindows.Tags";
            return File.Exists(path) ? File.ReadAllText(s, Encoding.UTF8).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToList() : new List<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    public static void WriteTags(string path, IEnumerable<string> tags)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes)0x00400000) != 0 || (attrs & FileAttributes.Offline) != 0) return; // cloud placeholder: don't hydrate
            var mtime = File.GetLastWriteTimeUtc(path);
            var list = tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToList();
            var stream = path + ":FinderForWindows.Tags";
            if (list.Count == 0) { try { File.Delete(stream); } catch { } }
            else File.WriteAllText(stream, string.Join("\n", list), new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, mtime);
        }
        catch { /* FAT/exFAT, network or cloud drives have no tags */ }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
