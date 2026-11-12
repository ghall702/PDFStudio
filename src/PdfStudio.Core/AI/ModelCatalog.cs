using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PdfStudio.Core.AI;

public enum ModelTier { FastEconomical, Balanced, AdvancedReasoning, MaximumCapability }

public sealed record ModelEntry(string Id, ModelTier Tier, bool Vision, bool StructuredOutput, IReadOnlyList<string> ReasoningEfforts, double? InputPerMTok, double? OutputPerMTok, bool IsSnapshot)
{
    public string TierLabel => Tier switch
    {
        ModelTier.FastEconomical => "Fast & Economical", ModelTier.Balanced => "Balanced",
        ModelTier.AdvancedReasoning => "Advanced Reasoning", _ => "Maximum Capability",
    };
    public string Display => $"{TierLabel} — {Id}";
    public bool SupportsReasoning => ReasoningEfforts.Count > 0;
}

/// <summary>
/// Rules that turn the account's live /v1/models list into a sensible selector. Shipped as defaults and
/// overridable by %APPDATA%\PDF Studio\model-policy.json so retirements can be handled without an app update.
/// Prices are ESTIMATES used only for cost previews; the user can edit them.
/// </summary>
public sealed class ModelPolicy
{
    /// <summary>Lowest GPT generation offered (older ones are legacy/retiring).</summary>
    public double MinGptVersion { get; set; } = 5.2;
    /// <summary>Ids/prefixes that are retired or close to retirement.</summary>
    public List<string> Retired { get; set; } = new()
    {
        "gpt-5-", "gpt-5.1", "gpt-5.3-codex", "o1", "o3", "o4", "gpt-4", "gpt-3.5", "chatgpt-4o", "gpt-image-1-mini", "gpt-image-1.5", "chatgpt-image",
    };
    /// <summary>Substrings that mark non-chat models (excluded from the general selector).</summary>
    public List<string> NonChat { get; set; } = new()
    {
        "audio", "realtime", "tts", "transcribe", "whisper", "embedding", "moderation", "dall-e", "davinci", "babbage", "search", "computer-use", "codex", "image", "cyber", "deep-research", "oss",
    };
    /// <summary>Reasoning effort values per family suffix; unknown families get the conservative default.</summary>
    public Dictionary<string, List<string>> ReasoningEfforts { get; set; } = new()
    {
        ["default"] = new() { "low", "medium", "high" },
        ["-pro"] = new() { "high" },
    };
    /// <summary>USD per 1M tokens (input, output), by tier. Estimates only.</summary>
    public Dictionary<string, double[]> Prices { get; set; } = new()
    {
        ["FastEconomical"] = new[] { 0.10, 0.80 },
        ["Balanced"] = new[] { 0.40, 3.20 },
        ["AdvancedReasoning"] = new[] { 2.00, 16.00 },
        ["MaximumCapability"] = new[] { 20.0, 160.0 },
        ["image-medium"] = new[] { 0.05 }, // per image
    };
}

public static partial class ModelCatalog
{
    private static readonly ConcurrentDictionary<string, bool> NoReasoning = new();
    public static ModelPolicy Policy { get; private set; } = LoadPolicy();

    private static ModelPolicy LoadPolicy()
    {
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PDF Studio", "model-policy.json");
            if (File.Exists(p)) return JsonSerializer.Deserialize<ModelPolicy>(File.ReadAllText(p)) ?? new();
        }
        catch { }
        return new();
    }

    public static void ReloadPolicy() => Policy = LoadPolicy();

    internal static void MarkNoReasoning(string model) => NoReasoning[model] = true;

    [GeneratedRegex(@"^gpt-(\d+)(?:\.(\d+))?(-mini|-nano|-pro|-chat-latest)?(-\d{4}-\d{2}-\d{2})?$")] private static partial Regex GptRx();
    [GeneratedRegex(@"^gpt-image-(\d+)(?:\.(\d+))?(-mini)?(-\d{4}-\d{2}-\d{2})?$")] private static partial Regex ImageRx();

    /// <summary>Chat/vision models suitable for the general selector, grouped by tier (snapshots hidden when an alias exists).</summary>
    public static List<ModelEntry> Classify(IEnumerable<string> ids, ModelPolicy? policy = null)
    {
        policy ??= Policy;
        var list = new List<ModelEntry>();
        var all = ids.ToList();
        foreach (var id in all)
        {
            var lower = id.ToLowerInvariant();
            if (policy.NonChat.Any(n => lower.Contains(n))) continue;
            if (IsRetired(lower, policy)) continue;
            var m = GptRx().Match(lower);
            if (!m.Success) continue;
            double version = double.Parse(m.Groups[1].Value + "." + (m.Groups[2].Success ? m.Groups[2].Value : "0"), System.Globalization.CultureInfo.InvariantCulture);
            if (version < policy.MinGptVersion) continue;
            string suffix = m.Groups[3].Value;
            if (suffix == "-chat-latest") continue; // ChatGPT alias, not a stable API model
            bool snapshot = m.Groups[4].Success;
            if (snapshot && all.Any(o => o.Equals(id[..^m.Groups[4].Length], StringComparison.OrdinalIgnoreCase))) continue;
            var tier = suffix switch { "-nano" => ModelTier.FastEconomical, "-mini" => ModelTier.Balanced, "-pro" => ModelTier.MaximumCapability, _ => ModelTier.AdvancedReasoning };
            var efforts = NoReasoning.ContainsKey(id) ? new List<string>()
                : policy.ReasoningEfforts.TryGetValue(suffix, out var e) ? e : policy.ReasoningEfforts["default"];
            var price = policy.Prices.TryGetValue(tier.ToString(), out var p) ? p : null;
            list.Add(new ModelEntry(id, tier, Vision: true, StructuredOutput: true, efforts, price?[0], price?.Length > 1 ? price[1] : null, snapshot));
        }
        // Newest generation first inside each tier.
        return list.OrderBy(e => e.Tier).ThenByDescending(e => VersionOf(e.Id)).ThenBy(e => e.IsSnapshot).ThenBy(e => e.Id).ToList();
    }

    /// <summary>"gpt-5-" retires gpt-5 and every gpt-5-* id; "o3" retires o3 and o3-*.</summary>
    private static bool IsRetired(string lower, ModelPolicy policy)
        => policy.Retired.Any(r => r.EndsWith('-')
            ? lower == r.TrimEnd('-') || lower.StartsWith(r, StringComparison.Ordinal)
            : lower == r || lower.StartsWith(r + "-", StringComparison.Ordinal));

    private static double VersionOf(string id)
    {
        var m = GptRx().Match(id.ToLowerInvariant());
        return m.Success ? double.Parse(m.Groups[1].Value + "." + (m.Groups[2].Success ? m.Groups[2].Value : "0"), System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>Image-generation models available (newest first).</summary>
    public static List<string> ImageModels(IEnumerable<string> ids, ModelPolicy? policy = null)
    {
        policy ??= Policy;
        return ids.Where(i => ImageRx().IsMatch(i.ToLowerInvariant()) && !IsRetired(i.ToLowerInvariant(), policy))
                  .OrderByDescending(i => { var m = ImageRx().Match(i.ToLowerInvariant()); return double.Parse(m.Groups[1].Value + "." + (m.Groups[2].Success ? m.Groups[2].Value : "0"), System.Globalization.CultureInfo.InvariantCulture); })
                  .ThenBy(i => i.Length).ToList();
    }

    /// <summary>Default pick per role from what the account actually has.</summary>
    public static string? Pick(IReadOnlyList<ModelEntry> models, ModelTier preferred)
        => models.FirstOrDefault(m => m.Tier == preferred && !m.IsSnapshot)?.Id
           ?? models.FirstOrDefault(m => m.Tier == preferred)?.Id
           ?? models.FirstOrDefault(m => m.Tier == ModelTier.Balanced)?.Id ?? models.FirstOrDefault()?.Id;

    public static ModelEntry? Find(IReadOnlyList<ModelEntry> models, string? id) => models.FirstOrDefault(m => m.Id == id);

    /// <summary>Estimated cost in USD (null when no price is known). Always shown as an estimate.</summary>
    public static double? EstimateCost(ModelEntry? m, long inputTokens, long outputTokens)
        => m?.InputPerMTok is { } i && m.OutputPerMTok is { } o ? (inputTokens * i + outputTokens * o) / 1_000_000.0 : null;

    /// <summary>~4 characters per token for English; images ≈ 1,100 tokens each at high detail.</summary>
    public static long EstimateTokens(string text) => (long)Math.Ceiling(text.Length / 3.8);
    public const long ImageTokens = 1100;
}

public sealed record UsageRecord(DateTime When, string Model, string Operation, long InputTokens, long OutputTokens, double? EstimatedUsd);

/// <summary>Local usage history (tokens as reported by the API; costs are estimates).</summary>
public sealed class UsageLedger
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly List<UsageRecord> _records;
    public event Action? Changed;

    public UsageLedger(string? path = null)
    {
        _path = path ?? Path.Combine(Services.AppSettings.AppDataFolder, "ai-usage.json");
        try { _records = File.Exists(_path) ? JsonSerializer.Deserialize<List<UsageRecord>>(File.ReadAllText(_path)) ?? new() : new(); }
        catch { _records = new(); }
    }

    public DateTime SessionStart { get; } = DateTime.Now;
    public IReadOnlyList<UsageRecord> Records { get { lock (_lock) return _records.ToList(); } }

    public void Add(string model, string operation, AiUsage usage, double? usd)
    {
        lock (_lock)
        {
            _records.Add(new UsageRecord(DateTime.Now, model, operation, usage.InputTokens, usage.OutputTokens, usd));
            if (_records.Count > 5000) _records.RemoveRange(0, 1000);
            try { File.WriteAllText(_path, JsonSerializer.Serialize(_records)); } catch { }
        }
        Changed?.Invoke();
    }

    public (long input, long output, double usd) Totals(DateTime since)
    {
        lock (_lock)
        {
            var r = _records.Where(x => x.When >= since).ToList();
            return (r.Sum(x => x.InputTokens), r.Sum(x => x.OutputTokens), r.Sum(x => x.EstimatedUsd ?? 0));
        }
    }

    public (long input, long output, double usd) Session => Totals(SessionStart);
    public (long input, long output, double usd) ThisMonth => Totals(new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1));

    public void Clear() { lock (_lock) { _records.Clear(); try { File.Delete(_path); } catch { } } Changed?.Invoke(); }
}
