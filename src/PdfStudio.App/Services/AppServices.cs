using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfStudio.Core.AI;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Services;

namespace PdfStudio.Services;

/// <summary>
/// App-wide singletons. Optional subsystems (AI client, OCR engines, conversion engines) are created on first use
/// and nothing AI-related is loaded or contacted unless the user enables and uses it.
/// </summary>
public static class AppServices
{
    public static AppSettings Settings { get; private set; } = null!;
    public static RecentFiles Recents { get; private set; } = null!;
    public static RenderHub Hub { get; private set; } = null!;
    public static BackgroundTaskManager Tasks { get; private set; } = null!;
    public static FileDialogService Dialogs { get; private set; } = null!;
    public static FinderService Finder { get; private set; } = null!;
    public static ISecretStore Secrets { get; } = new DpapiSecretStore();
    public static RecentThumbnails RecentThumbs { get; } = new();

    private static readonly Lazy<UsageLedger> LedgerLazy = new(() => new UsageLedger());
    public static UsageLedger Ledger => LedgerLazy.Value;

    public const string OpenAiKeyName = "openai-api-key";

    public static void Initialize()
    {
        Settings = AppSettings.Load();
        Recents = new RecentFiles();
        Core.Rendering.MemoryBudget.UserScale = Settings.CacheScale;
        Hub = new RenderHub(Application.Current.Dispatcher);
        Tasks = new BackgroundTaskManager(Settings.BackgroundConcurrency);
        Dialogs = new FileDialogService(Settings);
        Finder = new FinderService(Settings);
        TesseractEngine.ConfiguredPath = Settings.TesseractPath;
    }

    // ---- AI (created lazily, only when used) ----

    private static OpenAiClient? _ai;
    public static bool HasApiKey => !string.IsNullOrWhiteSpace(Secrets.Get(OpenAiKeyName));
    public static OpenAiClient Ai => _ai ??= new OpenAiClient(() => Secrets.Get(OpenAiKeyName));
    public static IReadOnlyList<ModelEntry> Models { get; set; } = Array.Empty<ModelEntry>();
    public static IReadOnlyList<string> ImageModels { get; set; } = Array.Empty<string>();

    public static async Task<IReadOnlyList<ModelEntry>> RefreshModelsAsync(CancellationToken ct = default)
    {
        var list = await Ai.ListModelsAsync(ct);
        Models = ModelCatalog.Classify(list.Select(m => m.Id));
        ImageModels = ModelCatalog.ImageModels(list.Select(m => m.Id));
        Settings.DefaultModel ??= ModelCatalog.Pick(Models, ModelTier.AdvancedReasoning);
        Settings.FastModel ??= ModelCatalog.Pick(Models, ModelTier.Balanced);
        Settings.ImageModel ??= ImageModels.FirstOrDefault();
        Settings.Save();
        return Models;
    }

    public static CopilotService CreateCopilot(string? model = null) => new(Ai, Ledger)
    {
        Models = Models, Model = model ?? Settings.DefaultModel ?? "gpt-5.5", ReasoningEffort = Settings.ReasoningEffort,
    };

    // ---- OCR ----

    private static bool _ocrRegistered;
    public static IOcrEngine? Ocr
    {
        get
        {
            if (!_ocrRegistered) { _ocrRegistered = true; OcrEngines.Register(new WindowsOcrEngine()); }
            return OcrEngines.Default(Settings.OcrEngine);
        }
    }

    public static void ReleaseAi() { _ai?.Dispose(); _ai = null; }
}

/// <summary>Small first-page thumbnails for the Home screen's recent files (disk cache keyed by path + mtime).</summary>
public sealed class RecentThumbnails
{
    private readonly string _folder = System.IO.Path.Combine(AppSettings.LocalDataFolder, "Thumbs");

    public async Task<ImageSource?> GetAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            Directory.CreateDirectory(_folder);
            var fi = new FileInfo(path);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToLowerInvariant() + fi.LastWriteTimeUtc.Ticks + fi.Length)))[..20];
            var file = System.IO.Path.Combine(_folder, key + ".png");
            if (!File.Exists(file))
            {
                await Task.Run(() =>
                {
                    using var doc = PdfDocument.Open(path);
                    var p = doc.GetPage(0);
                    double scale = 300.0 / Math.Max(p.Width, p.Height);
                    using var buf = doc.RenderPage(0, scale, Core.Documents.RenderOptions.Thumbnail, Core.Pdfium.GatePriority.Background)!;
                    File.WriteAllBytes(file, Core.Tools.PageImageExporter.Encode(buf, Core.Tools.PageImageFormat.Png, 100, 72, false));
                });
            }
            return WpfBitmaps.FromEncoded(await File.ReadAllBytesAsync(file));
        }
        catch { return null; }
    }
}
