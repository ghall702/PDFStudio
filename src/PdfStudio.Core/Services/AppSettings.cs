using System.Text.Json;
using System.Text.Json.Serialization;

namespace PdfStudio.Core.Services;

public enum ThemeMode { System, Light, Dark }
public enum DefaultViewMode { Continuous, SinglePage, TwoPage, TwoPageContinuous }
public enum DefaultZoom { FitWidth, FitPage, ActualSize, Remember }
public enum TranscriptionMethod { Ocr, Ai }

/// <summary>All user settings (JSON in %APPDATA%\PDF Studio). Secrets are NOT stored here (see ISecretStore).</summary>
public sealed class AppSettings
{
    // General
    public bool RestoreTabsOnStart { get; set; } = true;
    public bool OpenInNewTab { get; set; } = true;
    public int RecentFilesLimit { get; set; } = 30;
    public bool ConfirmBeforeClosingUnsaved { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;

    // Appearance
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public bool ReduceMotion { get; set; }
    public bool ShowPageShadows { get; set; } = true;
    public string AccentColor { get; set; } = "#0A84FF";

    // PDF viewing
    public DefaultViewMode ViewMode { get; set; } = DefaultViewMode.Continuous;
    public DefaultZoom Zoom { get; set; } = DefaultZoom.FitWidth;
    public bool SmoothScrolling { get; set; } = true;
    /// <summary>Mouse-wheel animation length (ms). Touchpads are never animated.</summary>
    public int WheelAnimationMs { get; set; } = 110;
    public double WheelScrollMultiplier { get; set; } = 1.0;
    public bool ShowThumbnailSidebar { get; set; } = true;
    public bool HighlightFormFields { get; set; } = true;
    public bool TwoPageCoverAlone { get; set; } = true;
    public bool DarkPagesInDarkMode { get; set; }

    // Performance
    /// <summary>Multiplier for cache budgets (0.5 = conservative, 1 = automatic, 2 = generous).</summary>
    public double CacheScale { get; set; } = 1.0;
    public int BackgroundConcurrency { get; set; } = 2;
    public bool ShowPerformanceOverlay { get; set; }

    // Editing
    public string DefaultFont { get; set; } = "Helvetica";
    public double DefaultFontSize { get; set; } = 12;
    public string AuthorName { get; set; } = Environment.UserName;
    public string HighlightColor { get; set; } = "#FFD60A";
    public bool KeepOriginalFontWhenPossible { get; set; } = true;

    // OCR & conversion
    public string OcrLanguage { get; set; } = "en-GB";
    public string? OcrEngine { get; set; }
    public string? TesseractPath { get; set; }
    public bool OcrDeskew { get; set; } = true;
    public int OcrDpi { get; set; } = 300;
    public bool WordPreserveLayoutDefault { get; set; }
    public string? LibreOfficePath { get; set; }

    // Compression
    public string CompressionDefault { get; set; } = "Recommended";
    public bool CompressionRemoveMetadata { get; set; }
    public string CompressedSuffix { get; set; } = " (compressed)";

    // Printing
    public string? LastPrinter { get; set; }
    public bool PrintAnnotations { get; set; } = true;
    public bool PrintAsImageFallback { get; set; } = true;
    public int PrintImageDpi { get; set; } = 300;

    // AI & OpenAI
    public bool AiEnabled { get; set; }
    public string? DefaultModel { get; set; }
    public string ReasoningEffort { get; set; } = "medium";
    public string? FastModel { get; set; }
    public string? VisionModel { get; set; }
    public string? ImageModel { get; set; }
    public TranscriptionMethod DefaultTranscription { get; set; } = TranscriptionMethod.Ocr;
    public string TranslationTargetLanguage { get; set; } = "English (UK)";
    public string ImageStyle { get; set; } = "Flat illustration";
    public string ImageQuality { get; set; } = "medium";
    public double? MonthlySpendWarningUsd { get; set; } = 10;
    public double? ConfirmAboveUsd { get; set; } = 0.25;
    public bool ConfirmBeforeUpload { get; set; } = true;
    public bool StoreConversationHistory { get; set; } = true;

    // Presentation generation
    public string DefaultTemplate { get; set; } = "minimal-modern";
    public string DefaultSlideFormat { get; set; } = "16:9";
    public string DefaultTextDensity { get; set; } = "Balanced";
    public string DefaultSpeakerNotes { get; set; } = "Brief";

    // Finder integration
    public bool UseFinder { get; set; } = true;
    public bool StartFinderIfNeeded { get; set; } = true;
    public bool NotifyFinderAfterExport { get; set; } = true;
    public bool ApplyFinderTags { get; set; }
    public string ExportTag { get; set; } = "Blue";

    // Privacy & security
    public bool ClearRecentsOnExit { get; set; }
    public bool CrashRecovery { get; set; } = true;
    public bool WarnBeforeInvalidatingSignatures { get; set; } = true;

    // Window state
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public double? SettingsWidth { get; set; }
    public double? SettingsHeight { get; set; }
    public List<string> OpenTabs { get; set; } = new();
    public bool RestoreOpenTabs { get; set; } = true;
    public Dictionary<string, string> Shortcuts { get; set; } = new();
    public List<string> FavoriteTools { get; set; } = new() { "edit", "annotate", "pages", "ocr", "sign", "copilot" };
    // i ♡ tools
    public List<string> FavouriteSuiteTools { get; set; } = new() { "merge", "compress", "pdf-to-word" };
    public List<string> RecentSuiteTools { get; set; } = new();
    public string? VeraPdfPath { get; set; }
    public string? LastToolOutputFolder { get; set; }

    [JsonIgnore] public string? FilePath { get; private set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string AppDataFolder
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PDF Studio");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string LocalDataFolder
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PDF Studio");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static AppSettings Load(string? path = null)
    {
        path ??= Path.Combine(AppDataFolder, "settings.json");
        AppSettings s;
        try { s = File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new() : new(); }
        catch { s = new(); try { File.Copy(path, path + ".corrupt", true); } catch { } }
        s.FilePath = path;
        return s;
    }

    public void Save()
    {
        var path = FilePath ?? Path.Combine(AppDataFolder, "settings.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, true);
        FilePath = path;
    }
}

public sealed record RecentFile(string Path, DateTime OpenedAt, bool Favorite = false, int LastPage = 0, double? Zoom = null);

/// <summary>Recent files and favourites (JSON), with the last page/zoom per file.</summary>
public sealed class RecentFiles
{
    private readonly string _path;
    private readonly object _lock = new();
    private List<RecentFile> _items;
    public event Action? Changed;

    public RecentFiles(string? path = null)
    {
        _path = path ?? Path.Combine(AppSettings.AppDataFolder, "recents.json");
        try { _items = File.Exists(_path) ? JsonSerializer.Deserialize<List<RecentFile>>(File.ReadAllText(_path)) ?? new() : new(); }
        catch { _items = new(); }
    }

    public IReadOnlyList<RecentFile> Items { get { lock (_lock) return _items.Where(i => !i.Favorite || true).OrderByDescending(i => i.OpenedAt).ToList(); } }
    public IReadOnlyList<RecentFile> Favorites { get { lock (_lock) return _items.Where(i => i.Favorite).OrderBy(i => System.IO.Path.GetFileName(i.Path)).ToList(); } }

    public RecentFile? Get(string path) { lock (_lock) return _items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)); }

    public void Touch(string path, int limit, int lastPage = 0, double? zoom = null)
    {
        lock (_lock)
        {
            var old = Get(path);
            _items.RemoveAll(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
            _items.Insert(0, new RecentFile(path, DateTime.Now, old?.Favorite ?? false, lastPage, zoom ?? old?.Zoom));
            var nonFav = _items.Where(i => !i.Favorite).Skip(limit).ToList();
            foreach (var x in nonFav) _items.Remove(x);
        }
        Save();
    }

    public void SetFavorite(string path, bool fav)
    {
        lock (_lock)
        {
            var i = _items.FindIndex(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) _items[i] = _items[i] with { Favorite = fav }; else if (fav) _items.Add(new RecentFile(path, DateTime.Now, true));
        }
        Save();
    }

    public void Remove(string path) { lock (_lock) _items.RemoveAll(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)); Save(); }
    public void ClearRecents() { lock (_lock) _items.RemoveAll(i => !i.Favorite); Save(); }

    private void Save()
    {
        try { lock (_lock) File.WriteAllText(_path, JsonSerializer.Serialize(_items)); } catch { }
        Changed?.Invoke();
    }
}

/// <summary>Stores secrets (the OpenAI key) with OS protection. The Windows app uses DPAPI (per-user).</summary>
public interface ISecretStore
{
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
}
