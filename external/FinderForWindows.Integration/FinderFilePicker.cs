using System.Diagnostics;
using System.Runtime.InteropServices;
using DownloadDock.Integration;

namespace FinderForWindows.Integration;

/// <summary>What to do when Finder can't show the picker.</summary>
public enum PickerFallback
{
    /// <summary>Show the standard Windows dialog instead (default).</summary>
    NativeDialog,
    /// <summary>Return a result with <see cref="FilePickerResult.Error"/> set; the app decides.</summary>
    None,
}

public enum PickerSource { Finder, NativeDialog, None }

public sealed class FinderFilePickerOptions
{
    /// <summary>Your app's name (≤ 64 chars). Finder remembers the last folder per client name.</summary>
    public string ClientName { get; init; } = "FinderFilePickerClient";
    public string? ClientVersion { get; init; }
    public PickerFallback Fallback { get; init; } = PickerFallback.NativeDialog;
    /// <summary>Start Finder (registered path, only if it allows being started) when it isn't running.</summary>
    public bool StartFinderIfNeeded { get; init; } = true;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(1.5);
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>Override the pipe (tests). Default: <see cref="IntegrationEndpoints.FinderPipeName"/>.</summary>
    public string? PipeName { get; init; }
}

/// <summary>Options common to every picker call.</summary>
public abstract class PickerOptions
{
    /// <summary>Your window (HWND). The picker is owned by it and, if <see cref="Modal"/>, disables it while open.</summary>
    public IntPtr OwnerWindow { get; set; }
    public bool Modal { get; set; } = true;
    public string? Title { get; set; }
    public string? ConfirmLabel { get; set; }
    public string? InitialFolder { get; set; }
    public List<FileTypeFilter> Filters { get; } = new();
    public int FilterIndex { get; set; }
    /// <summary>Optional id (letters, digits, '.', '-', '_'); generated when null.</summary>
    public string? PickerId { get; set; }

    internal void CopyTo(PickerRequest r)
    {
        r.PickerId = PickerId ?? "p-" + Guid.NewGuid().ToString("N");
        r.OwnerWindow = OwnerWindow.ToInt64();
        r.Modal = Modal;
        r.Title = Title;
        r.ConfirmLabel = ConfirmLabel;
        r.InitialFolder = InitialFolder;
        r.Filters = Filters.Count > 0 ? Filters.ToList() : null;
        r.FilterIndex = FilterIndex;
    }
}

public sealed class OpenFileOptions : PickerOptions
{
    public bool AllowMultiple { get; set; }
}

public sealed class SaveFileOptions : PickerOptions
{
    public string? SuggestedName { get; set; }
    public string? DefaultExtension { get; set; }
    public bool OverwritePrompt { get; set; } = true;
}

public sealed class PickFolderOptions : PickerOptions
{
}

/// <summary>The outcome of a picker call. Never thrown: cancellation and unavailability are results.</summary>
public sealed class FilePickerResult
{
    public bool IsSelected => Status == PickerStatus.Selected;
    /// <summary>The user (or your app) cancelled a picker that was shown — Finder's or the Windows dialog.</summary>
    public bool IsCancelled => Status == PickerStatus.Cancelled && !IsFailed;
    /// <summary>No picker could be shown or it failed (see <see cref="Error"/>); nothing was chosen.</summary>
    public bool IsFailed { get; init; }
    public string Status { get; init; } = PickerStatus.Cancelled;
    public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<PickedItem> Items { get; init; } = Array.Empty<PickedItem>();
    public int FilterIndex { get; init; }
    public bool ReplaceConfirmed { get; init; }
    /// <summary>Who showed the picker.</summary>
    public PickerSource Source { get; init; }
    /// <summary>Why Finder wasn't used / failed (an IntegrationErrorCodes value), or null.</summary>
    public string? Error { get; init; }
    public string? Message { get; init; }

    internal static FilePickerResult From(PickerResult r, PickerSource source, string? error = null, string? message = null) => new()
    {
        Status = r.Status,
        Paths = r.Paths,
        Items = r.Items,
        FilterIndex = r.FilterIndex,
        ReplaceConfirmed = r.ReplaceConfirmed,
        Source = source,
        Error = error,
        Message = message,
    };
}

/// <summary>
/// Shows Finder for Windows as your app's Open / Save / Select Folder dialog, falling back to the Windows dialogs when
/// Finder isn't installed, running, enabled, compatible or responsive. Thread-safe; reuse one instance for the app's
/// lifetime. Results are only paths and metadata — the app reads/writes files itself.
/// </summary>
public sealed class FinderFilePicker : IAsyncDisposable
{
    private readonly FinderFilePickerOptions _options;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private IntegrationClient? _client;

    public FinderFilePicker(FinderFilePickerOptions? options = null) => _options = options ?? new FinderFilePickerOptions();

    /// <summary>True when Finder has registered itself for this user (HKCU\Software\FinderForWindows\Integration).</summary>
    public static bool IsFinderInstalled() => AppRegistrationStore.ReadFinder() is not null;

    /// <summary>True when a running Finder offers the File Picker API right now (connects if needed; doesn't start Finder).</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        var (client, _) = await ConnectAsync(startIfNeeded: false, ct).ConfigureAwait(false);
        return client?.Server?.Capabilities.Contains(FilePickerCommands.PickOpenFile) == true;
    }

    public Task<FilePickerResult> OpenFileAsync(OpenFileOptions options, CancellationToken ct = default)
    {
        var r = new OpenFileRequest { AllowMultiple = options.AllowMultiple };
        options.CopyTo(r);
        return PickAsync(PickerKind.Open, FilePickerCommands.PickOpenFile, r, ct);
    }

    public Task<FilePickerResult> SaveFileAsync(SaveFileOptions options, CancellationToken ct = default)
    {
        var r = new SaveFileRequest { SuggestedName = options.SuggestedName, DefaultExtension = options.DefaultExtension, OverwritePrompt = options.OverwritePrompt };
        options.CopyTo(r);
        return PickAsync(PickerKind.Save, FilePickerCommands.PickSaveFile, r, ct);
    }

    public Task<FilePickerResult> PickFolderAsync(PickFolderOptions options, CancellationToken ct = default)
    {
        var r = new PickFolderRequest();
        options.CopyTo(r);
        return PickAsync(PickerKind.Folder, FilePickerCommands.PickFolder, r, ct);
    }

    private async Task<FilePickerResult> PickAsync(PickerKind kind, string command, PickerRequest request, CancellationToken ct)
    {
        if (PickerRules.Validate(kind, request) is { } invalid)
            throw new ArgumentException($"{invalid.Code}: {invalid.Message}");

        var (client, connectError) = await ConnectAsync(_options.StartFinderIfNeeded, ct).ConfigureAwait(false);
        if (client is null) return await FallbackAsync(kind, request, connectError ?? IntegrationErrorCodes.Unavailable, "Finder isn't running.").ConfigureAwait(false);
        if (client.Server?.Capabilities.Contains(command) != true)
            return await FallbackAsync(kind, request, IntegrationErrorCodes.UnknownCommand, "This Finder doesn't offer the File Picker API.").ConfigureAwait(false);

        try
        {
            AllowSetForegroundWindow(client.Server.ProcessId);
            // Cancelling the token asks Finder to close the picker; the "cancelled" response still arrives normally.
            using var registration = ct.Register(() => _ = CancelQuietly(client, request.PickerId!));
            var result = await client.SendAsync<PickerResult>(command, request, FilePickerApi.MaxPickerDuration, CancellationToken.None).ConfigureAwait(false)
                         ?? PickerResult.Cancelled(request.FilterIndex);
            return FilePickerResult.From(result, PickerSource.Finder);
        }
        catch (IntegrationException ex) when (ex.Code is IntegrationErrorCodes.InvalidArgument or IntegrationErrorCodes.InvalidPath or IntegrationErrorCodes.Busy)
        {
            // Request problems are the app's to handle; showing another dialog wouldn't help.
            return new FilePickerResult { Status = PickerStatus.Cancelled, Source = PickerSource.Finder, Error = ex.Code, Message = ex.Message, IsFailed = true };
        }
        catch (IntegrationException ex)
        {
            if (ct.IsCancellationRequested) return new FilePickerResult { Status = PickerStatus.Cancelled, Source = PickerSource.Finder };
            return await FallbackAsync(kind, request, ex.Code, ex.Message).ConfigureAwait(false);
        }
        finally
        {
            // If Finder crashed while a modal picker was open, don't leave the app's window disabled.
            if (request.Modal && request.OwnerWindow != 0 && IsWindow(new IntPtr(request.OwnerWindow)))
                EnableWindow(new IntPtr(request.OwnerWindow), true);
        }
    }

    private static async Task CancelQuietly(IntegrationClient client, string pickerId)
    {
        try { await client.SendAsync<CancelPickerResult>(FilePickerCommands.CancelPicker, new CancelPickerRequest { PickerId = pickerId }, TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task<FilePickerResult> FallbackAsync(PickerKind kind, PickerRequest request, string error, string message)
    {
        if (_options.Fallback == PickerFallback.None)
            return new FilePickerResult { Status = PickerStatus.Cancelled, Source = PickerSource.None, Error = error, Message = message, IsFailed = true };
        var native = await NativeFileDialog.ShowAsync(kind, request).ConfigureAwait(false);
        return FilePickerResult.From(native, PickerSource.NativeDialog, error, message);
    }

    private async Task<(IntegrationClient? Client, string? Error)> ConnectAsync(bool startIfNeeded, CancellationToken ct)
    {
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true }) return (_client, null);
            if (_client is not null) { await _client.DisposeAsync().ConfigureAwait(false); _client = null; }

            var (client, error) = await TryConnectOnce().ConfigureAwait(false);
            if (client is not null || !startIfNeeded) return (client, error);

            var reg = AppRegistrationStore.ReadFinder();
            if (reg is null) return (null, IntegrationErrorCodes.Unavailable);
            if (!reg.AllowLaunchByPeer || !AppRegistrationStore.IsAcceptableExecutable(reg.ExecutablePath)) return (null, IntegrationErrorCodes.Disabled);
            try
            {
                Process.Start(new ProcessStartInfo(reg.ExecutablePath, "--background") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(reg.ExecutablePath) })?.Dispose();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return (null, IntegrationErrorCodes.Unavailable);
            }
            var deadline = DateTime.UtcNow + _options.StartTimeout;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                (client, error) = await TryConnectOnce().ConfigureAwait(false);
                if (client is not null) return (client, null);
            }
            return (null, error ?? IntegrationErrorCodes.Timeout);
        }
        finally
        {
            _connectLock.Release();
        }

        async Task<(IntegrationClient?, string?)> TryConnectOnce()
        {
            var c = new IntegrationClient(new IntegrationClientOptions
            {
                PipeName = _options.PipeName ?? IntegrationEndpoints.FinderPipeName(),
                ClientName = _options.ClientName,
                ClientVersion = _options.ClientVersion,
                ConnectTimeout = _options.ConnectTimeout,
            });
            try
            {
                await c.ConnectAsync(ct).ConfigureAwait(false);
                _client = c;
                return (c, null);
            }
            catch (IntegrationException ex)
            {
                await c.DisposeAsync().ConfigureAwait(false);
                return (null, ex.Code);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
        _connectLock.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr hwnd, bool enable);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
}
