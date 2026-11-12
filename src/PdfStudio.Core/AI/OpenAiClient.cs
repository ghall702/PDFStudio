using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PdfStudio.Core.AI;

public enum AiErrorKind { InvalidKey, InsufficientCredit, RateLimited, ModelUnavailable, UnsupportedParameter, ContentRejected, Network, Timeout, Server, Cancelled, Other }

public sealed class AiException : Exception
{
    public AiErrorKind Kind { get; }
    public int? Status { get; }
    public AiException(AiErrorKind kind, string message, int? status = null, Exception? inner = null) : base(message, inner) { Kind = kind; Status = status; }

    /// <summary>A sentence suitable for showing to the user.</summary>
    public string Friendly => Kind switch
    {
        AiErrorKind.InvalidKey => "The OpenAI API key was rejected. Check it in Settings ▸ AI & OpenAI.",
        AiErrorKind.InsufficientCredit => "Your OpenAI account has no remaining credit or has reached its spending limit (API billing is separate from ChatGPT).",
        AiErrorKind.RateLimited => "OpenAI is rate-limiting requests right now. Please try again in a moment.",
        AiErrorKind.ModelUnavailable => "The selected model isn't available to your API account. Choose another model in Settings.",
        AiErrorKind.Network => "Couldn't reach OpenAI. Check your internet connection.",
        AiErrorKind.Timeout => "OpenAI took too long to respond.",
        AiErrorKind.Cancelled => "Cancelled.",
        _ => Message,
    };
}

public sealed record AiUsage(long InputTokens, long OutputTokens, long ReasoningTokens = 0, long CachedInputTokens = 0)
{
    public static AiUsage operator +(AiUsage a, AiUsage b) => new(a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens, a.ReasoningTokens + b.ReasoningTokens, a.CachedInputTokens + b.CachedInputTokens);
    public static readonly AiUsage Zero = new(0, 0);
}

/// <summary>One part of a message: text or an image (data URL).</summary>
public sealed record AiContent(string? Text = null, byte[]? Image = null, string ImageMime = "image/jpeg", string Detail = "high");

public sealed record AiMessage(string Role, IReadOnlyList<AiContent> Content)
{
    public static AiMessage User(string text) => new("user", new[] { new AiContent(text) });
    public static AiMessage Developer(string text) => new("developer", new[] { new AiContent(text) });
    public static AiMessage Assistant(string text) => new("assistant", new[] { new AiContent(text) });
}

public sealed record AiRequest
{
    public required string Model { get; init; }
    public required IReadOnlyList<AiMessage> Input { get; init; }
    public string? Instructions { get; init; }
    /// <summary>Only sent when the model supports it (see ModelCatalog).</summary>
    public string? ReasoningEffort { get; init; }
    public int? MaxOutputTokens { get; init; }
    /// <summary>JSON schema for structured output (strict).</summary>
    public JsonObject? JsonSchema { get; init; }
    public string SchemaName { get; init; } = "result";
}

public sealed record AiResponse(string Text, AiUsage Usage, string Model, string? ResponseId);

public sealed record ModelInfo(string Id, long Created, string OwnedBy);

/// <summary>
/// Minimal client for the OpenAI Responses API (streaming), Models and Images endpoints. Requests use
/// store=false so prompts/outputs aren't retained for later retrieval. The key is supplied per call by a provider
/// (DPAPI-protected store); it is never logged.
/// </summary>
public sealed class OpenAiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<string?> _key;
    public Uri BaseUri { get; }
    public int MaxRetries { get; init; } = 3;

    public OpenAiClient(Func<string?> apiKey, HttpMessageHandler? handler = null, Uri? baseUri = null)
    {
        _key = apiKey;
        BaseUri = baseUri ?? new Uri("https://api.openai.com/v1/");
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts below; long generations stream for minutes
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PDFStudio/1.0");
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path, JsonNode? body = null)
    {
        var key = _key();
        if (string.IsNullOrWhiteSpace(key)) throw new AiException(AiErrorKind.InvalidKey, "No OpenAI API key is configured.");
        var req = new HttpRequestMessage(method, new Uri(BaseUri, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make, bool stream, TimeSpan timeout, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (!stream) cts.CancelAfter(timeout);
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(make(), stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, stream ? ct : cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new AiException(AiErrorKind.Cancelled, "Cancelled."); }
            catch (OperationCanceledException ex) { if (attempt < MaxRetries) continue; throw new AiException(AiErrorKind.Timeout, "Request timed out.", null, ex); }
            catch (HttpRequestException ex) { if (attempt < MaxRetries) { await Task.Delay(Backoff(attempt, null), ct).ConfigureAwait(false); continue; } throw new AiException(AiErrorKind.Network, ex.Message, null, ex); }

            if (resp.IsSuccessStatusCode) return resp;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var err = MapError((int)resp.StatusCode, body);
            bool retryable = err.Kind is AiErrorKind.RateLimited or AiErrorKind.Server;
            if (retryable && attempt < MaxRetries)
            {
                await Task.Delay(Backoff(attempt, resp.Headers.RetryAfter?.Delta), ct).ConfigureAwait(false);
                resp.Dispose();
                continue;
            }
            resp.Dispose();
            throw err;
        }
    }

    private static TimeSpan Backoff(int attempt, TimeSpan? retryAfter)
        => retryAfter ?? TimeSpan.FromMilliseconds(Math.Min(20000, 800 * Math.Pow(2, attempt) + Random.Shared.Next(250)));

    internal static AiException MapError(int status, string body)
    {
        string? code = null, type = null, message = null, param = null;
        try
        {
            var e = JsonNode.Parse(body)?["error"];
            code = e?["code"]?.GetValue<string>(); type = e?["type"]?.GetValue<string>(); message = e?["message"]?.GetValue<string>(); param = e?["param"]?.GetValue<string>();
        }
        catch { }
        message ??= $"OpenAI returned HTTP {status}.";
        if (status == 401) return new AiException(AiErrorKind.InvalidKey, message, status);
        if (code == "insufficient_quota" || type == "insufficient_quota" || code == "billing_hard_limit_reached") return new AiException(AiErrorKind.InsufficientCredit, message, status);
        if (status == 429) return new AiException(AiErrorKind.RateLimited, message, status);
        if (code == "model_not_found" || status == 404 || (status == 403 && message.Contains("model", StringComparison.OrdinalIgnoreCase))) return new AiException(AiErrorKind.ModelUnavailable, message, status);
        if (status == 400 && (code == "unsupported_parameter" || code == "unsupported_value" || (param?.StartsWith("reasoning", StringComparison.Ordinal) ?? false)))
            return new AiException(AiErrorKind.UnsupportedParameter, message + (param != null ? $" ({param})" : ""), status);
        if (status == 400 && code is "content_policy_violation" or "moderation_blocked") return new AiException(AiErrorKind.ContentRejected, message, status);
        if (status >= 500) return new AiException(AiErrorKind.Server, message, status);
        return new AiException(AiErrorKind.Other, message, status);
    }

    // ------------------------------------------------------------------ models

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct = default)
    {
        using var resp = await SendAsync(() => NewRequest(HttpMethod.Get, "models"), false, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return json?["data"]?.AsArray().Select(m => new ModelInfo(m!["id"]!.GetValue<string>(), m["created"]?.GetValue<long>() ?? 0, m["owned_by"]?.GetValue<string>() ?? "")).ToList()
               ?? new List<ModelInfo>();
    }

    /// <summary>Cheap authenticated call used by "Test connection".</summary>
    public async Task<int> TestAsync(CancellationToken ct = default) => (await ListModelsAsync(ct).ConfigureAwait(false)).Count;

    // ------------------------------------------------------------------ responses

    internal static JsonObject BuildBody(AiRequest r, bool stream)
    {
        var input = new JsonArray();
        foreach (var m in r.Input)
        {
            var content = new JsonArray();
            foreach (var c in m.Content)
            {
                if (c.Image != null)
                    content.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{c.ImageMime};base64,{Convert.ToBase64String(c.Image)}", ["detail"] = c.Detail });
                else if (c.Text != null)
                    content.Add(new JsonObject { ["type"] = m.Role == "assistant" ? "output_text" : "input_text", ["text"] = c.Text });
            }
            input.Add(new JsonObject { ["role"] = m.Role, ["content"] = content });
        }
        var body = new JsonObject { ["model"] = r.Model, ["input"] = input, ["store"] = false, ["stream"] = stream };
        if (r.Instructions != null) body["instructions"] = r.Instructions;
        if (r.ReasoningEffort != null) body["reasoning"] = new JsonObject { ["effort"] = r.ReasoningEffort };
        if (r.MaxOutputTokens is { } mo) body["max_output_tokens"] = mo;
        if (r.JsonSchema != null)
            body["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = r.SchemaName, ["schema"] = r.JsonSchema.DeepClone(), ["strict"] = true } };
        return body;
    }

    /// <summary>Streams a response; <paramref name="onDelta"/> receives text as it arrives (on a pool thread).</summary>
    public async Task<AiResponse> StreamAsync(AiRequest request, Action<string>? onDelta, CancellationToken ct = default)
    {
        try { return await StreamCoreAsync(request, onDelta, ct).ConfigureAwait(false); }
        catch (AiException ex) when (ex.Kind == AiErrorKind.UnsupportedParameter && request.ReasoningEffort != null)
        {
            // The model doesn't accept reasoning controls: retry once without them.
            ModelCatalog.MarkNoReasoning(request.Model);
            return await StreamCoreAsync(request with { ReasoningEffort = null }, onDelta, ct).ConfigureAwait(false);
        }
    }

    private async Task<AiResponse> StreamCoreAsync(AiRequest request, Action<string>? onDelta, CancellationToken ct)
    {
        var body = BuildBody(request, stream: true);
        using var resp = await SendAsync(() => NewRequest(HttpMethod.Post, "responses", body), true, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(s, Encoding.UTF8);
        var text = new StringBuilder();
        AiUsage usage = AiUsage.Zero;
        string model = request.Model;
        string? id = null;
        // Idle timeout: if no bytes arrive for 2 minutes, give up.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromMinutes(2));
            string? line;
            try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new AiException(AiErrorKind.Cancelled, "Cancelled."); }
            catch (OperationCanceledException) { throw new AiException(AiErrorKind.Timeout, "The response stalled."); }
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            JsonNode? ev;
            try { ev = JsonNode.Parse(data); } catch { continue; }
            var type = ev?["type"]?.GetValue<string>();
            switch (type)
            {
                case "response.output_text.delta":
                    var d = ev!["delta"]?.GetValue<string>() ?? "";
                    text.Append(d);
                    onDelta?.Invoke(d);
                    break;
                case "response.completed":
                case "response.incomplete":
                    var r = ev!["response"];
                    usage = ParseUsage(r?["usage"]);
                    model = r?["model"]?.GetValue<string>() ?? model;
                    id = r?["id"]?.GetValue<string>();
                    if (text.Length == 0) text.Append(ExtractOutputText(r));
                    if (type == "response.incomplete")
                    {
                        var reason = r?["incomplete_details"]?["reason"]?.GetValue<string>();
                        text.Append($"\n\n[Response was cut short: {reason ?? "limit reached"}]");
                    }
                    break;
                case "response.failed":
                    var msg = ev!["response"]?["error"]?["message"]?.GetValue<string>() ?? "The response failed.";
                    throw new AiException(AiErrorKind.Server, msg);
                case "error":
                    throw MapError(400, new JsonObject { ["error"] = ev!["error"]?.DeepClone() ?? new JsonObject { ["message"] = ev["message"]?.GetValue<string>() } }.ToJsonString());
            }
        }
        return new AiResponse(text.ToString(), usage, model, id);
    }

    /// <summary>Structured (JSON schema) response, parsed.</summary>
    public async Task<(JsonNode json, AiUsage usage)> JsonAsync(AiRequest request, CancellationToken ct = default)
    {
        if (request.JsonSchema == null) throw new ArgumentException("JsonSchema is required.");
        var r = await StreamAsync(request, null, ct).ConfigureAwait(false);
        var t = r.Text.Trim();
        if (t.StartsWith("```")) t = t.Trim('`').Replace("json\n", "", StringComparison.OrdinalIgnoreCase);
        try { return (JsonNode.Parse(t)!, r.Usage); }
        catch (JsonException ex) { throw new AiException(AiErrorKind.Other, "The model returned malformed JSON.", null, ex); }
    }

    internal static AiUsage ParseUsage(JsonNode? u) => u == null ? AiUsage.Zero : new AiUsage(
        u["input_tokens"]?.GetValue<long>() ?? 0, u["output_tokens"]?.GetValue<long>() ?? 0,
        u["output_tokens_details"]?["reasoning_tokens"]?.GetValue<long>() ?? 0, u["input_tokens_details"]?["cached_tokens"]?.GetValue<long>() ?? 0);

    private static string ExtractOutputText(JsonNode? response)
    {
        var sb = new StringBuilder();
        foreach (var item in response?["output"]?.AsArray() ?? new JsonArray())
            foreach (var c in item?["content"]?.AsArray() ?? new JsonArray())
                if (c?["type"]?.GetValue<string>() == "output_text") sb.Append(c["text"]?.GetValue<string>());
        return sb.ToString();
    }

    // ------------------------------------------------------------------ images

    /// <summary>Generates one image (PNG/JPEG bytes). Size e.g. "1536x1024"; quality low|medium|high.</summary>
    public async Task<(byte[] image, AiUsage usage)> GenerateImageAsync(string model, string prompt, string size = "1536x1024", string quality = "medium", CancellationToken ct = default)
    {
        var body = new JsonObject { ["model"] = model, ["prompt"] = prompt, ["size"] = size, ["quality"] = quality, ["n"] = 1 };
        using var resp = await SendAsync(() => NewRequest(HttpMethod.Post, "images/generations", body), false, TimeSpan.FromMinutes(4), ct).ConfigureAwait(false);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var b64 = json?["data"]?[0]?["b64_json"]?.GetValue<string>();
        if (b64 == null)
        {
            var url = json?["data"]?[0]?["url"]?.GetValue<string>();
            if (url == null) throw new AiException(AiErrorKind.Other, "No image was returned.");
            return (await _http.GetByteArrayAsync(url, ct).ConfigureAwait(false), ParseUsage(json?["usage"]));
        }
        return (Convert.FromBase64String(b64), ParseUsage(json?["usage"]));
    }

    public void Dispose() => _http.Dispose();
}
