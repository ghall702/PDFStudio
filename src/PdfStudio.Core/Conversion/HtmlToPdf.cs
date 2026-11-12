using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PdfStudio.Core.Conversion;

public enum HtmlPaper { A4, Letter, Legal, A3, A5 }

public sealed record HtmlToPdfOptions
{
    public HtmlPaper Paper { get; init; } = HtmlPaper.A4;
    public bool Landscape { get; init; }
    public double MarginMm { get; init; } = 12;
    public bool PrintBackground { get; init; } = true;
    public double Scale { get; init; } = 1;
    /// <summary>Use the page's own CSS @page size when it declares one.</summary>
    public bool PreferCssPageSize { get; init; }
    public int TimeoutSeconds { get; init; } = 90;
}

/// <summary>
/// HTML → PDF with the browser engine already on the PC (Microsoft Edge on Windows; Chrome/Chromium elsewhere), driven
/// headless through the DevTools protocol so paper size, margins, orientation and backgrounds apply to local files and
/// web pages alike. The browser runs only for the conversion, with a throwaway profile, and is closed afterwards —
/// nothing is bundled and nothing stays running.
/// </summary>
public static class HtmlToPdf
{
    /// <summary>Override for tests/settings.</summary>
    public static string? BrowserPath { get; set; }

    public static string? FindBrowser()
    {
        if (BrowserPath != null && File.Exists(BrowserPath)) return BrowserPath;
        var env = Environment.GetEnvironmentVariable("PDFSTUDIO_BROWSER");
        if (env != null && File.Exists(env)) return env;
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                candidates.Add(Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
                candidates.Add(Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
            }
        }
        else
        {
            candidates.AddRange(new[] { "/usr/bin/microsoft-edge", "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/opt/pw-browsers/chromium",
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" });
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static bool IsUrl(string s) => Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    public static async Task ConvertAsync(string source, string outputPath, HtmlToPdfOptions? options = null, CancellationToken ct = default)
    {
        var o = options ?? new HtmlToPdfOptions();
        var browser = FindBrowser() ?? throw new InvalidOperationException("HTML to PDF uses Microsoft Edge, which is part of Windows. It wasn't found on this PC.");
        string url;
        if (IsUrl(source)) url = source;
        else if (File.Exists(source)) url = new Uri(Path.GetFullPath(source)).AbsoluteUri;
        else throw new FileNotFoundException("The HTML file wasn't found.", source);

        var profile = Path.Combine(Path.GetTempPath(), "pdfstudio-html-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync",
                     "--disable-background-networking", "--mute-audio", "--hide-scrollbars", "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                     "--user-data-dir=" + profile, "about:blank" })
            psi.ArgumentList.Add(a);
        // Linux CI/containers often lack the user namespaces Chrome's sandbox needs; Windows keeps the sandbox.
        if (!OperatingSystem.IsWindows()) psi.ArgumentList.Insert(0, "--no-sandbox");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("The browser couldn't be started.");
        var stderr = new System.Text.StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null && stderr.Length < 4000) stderr.AppendLine(e.Data); }; proc.BeginErrorReadLine();
        proc.OutputDataReceived += (_, _) => { }; proc.BeginOutputReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(o.TimeoutSeconds));
        try
        {
            var portFile = Path.Combine(profile, "DevToolsActivePort");
            string[]? lines = null;
            while (lines == null)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (proc.HasExited) throw new InvalidOperationException("The browser closed unexpectedly. " + stderr.ToString().Trim().Split('\n').LastOrDefault());
                if (File.Exists(portFile))
                {
                    try { var l = (await File.ReadAllTextAsync(portFile, timeout.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries); if (l.Length >= 2) lines = l; } catch (IOException) { }
                }
                if (lines == null) await Task.Delay(50, timeout.Token);
            }
            await using var cdp = await Cdp.ConnectAsync(new Uri($"ws://127.0.0.1:{lines[0].Trim()}{lines[1].Trim()}"), timeout.Token);
            var target = await cdp.SendAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, null, timeout.Token);
            var attach = await cdp.SendAsync("Target.attachToTarget", new JsonObject { ["targetId"] = target["targetId"]!.GetValue<string>(), ["flatten"] = true }, null, timeout.Token);
            var session = attach["sessionId"]!.GetValue<string>();
            await cdp.SendAsync("Page.enable", new JsonObject(), session, timeout.Token);
            await cdp.SendAsync("Page.setLifecycleEventsEnabled", new JsonObject { ["enabled"] = true }, session, timeout.Token);
            var loaded = cdp.WaitForEvent("Page.loadEventFired", session);
            var idle = cdp.WaitForEvent("Page.lifecycleEvent", session, p => p?["name"]?.GetValue<string>() == "networkIdle");
            var nav = await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = url }, session, timeout.Token);
            if (nav["errorText"]?.GetValue<string>() is { Length: > 0 } err) throw new InvalidOperationException("The page couldn't be loaded: " + err);
            await loaded.WaitAsync(timeout.Token);
            // Give late resources (fonts, images, scripts) a moment, but don't wait forever on chatty pages.
            await Task.WhenAny(idle, Task.Delay(TimeSpan.FromSeconds(8), timeout.Token));
            await cdp.SendAsync("Emulation.setEmulatedMedia", new JsonObject { ["media"] = "print" }, session, timeout.Token);
            var (w, h) = PaperInches(o.Paper);
            double m = o.MarginMm / 25.4;
            var pdf = await cdp.SendAsync("Page.printToPDF", new JsonObject
            {
                ["paperWidth"] = w, ["paperHeight"] = h, ["landscape"] = o.Landscape,
                ["marginTop"] = m, ["marginBottom"] = m, ["marginLeft"] = m, ["marginRight"] = m,
                ["printBackground"] = o.PrintBackground, ["scale"] = Math.Clamp(o.Scale, 0.1, 2),
                ["displayHeaderFooter"] = false, ["preferCSSPageSize"] = o.PreferCssPageSize,
            }, session, timeout.Token);
            var data = Convert.FromBase64String(pdf["data"]!.GetValue<string>());
            await File.WriteAllBytesAsync(outputPath, data, ct);
            try { await cdp.SendAsync("Browser.close", new JsonObject(), null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The page didn't finish loading within {o.TimeoutSeconds} seconds.");
        }
        finally
        {
            try { if (!proc.HasExited) { proc.Kill(true); proc.WaitForExit(3000); } } catch { }
            for (int i = 0; i < 10; i++) { try { Directory.Delete(profile, true); break; } catch { Thread.Sleep(100); } }
        }
    }

    public static (double w, double h) PaperInches(HtmlPaper p) => p switch
    {
        HtmlPaper.Letter => (8.5, 11), HtmlPaper.Legal => (8.5, 14), HtmlPaper.A3 => (11.69, 16.54), HtmlPaper.A5 => (5.83, 8.27), _ => (8.27, 11.69),
    };

    /// <summary>Minimal Chrome DevTools Protocol client (flattened sessions).</summary>
    private sealed class Cdp : IAsyncDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> _pending = new();
        private readonly ConcurrentDictionary<Guid, (string method, string? session, Func<JsonNode?, bool> match, TaskCompletionSource tcs)> _waiters = new();
        private readonly CancellationTokenSource _cts = new();
        private int _id;
        private Task? _loop;

        public static async Task<Cdp> ConnectAsync(Uri uri, CancellationToken ct)
        {
            var c = new Cdp();
            c._ws.Options.Proxy = null; // local loopback only
            await c._ws.ConnectAsync(uri, ct);
            c._loop = Task.Run(c.ReceiveLoop);
            return c;
        }

        public Task WaitForEvent(string method, string? session, Func<JsonNode?, bool>? match = null)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[Guid.NewGuid()] = (method, session, match ?? (_ => true), tcs);
            return tcs.Task;
        }

        public async Task<JsonNode> SendAsync(string method, JsonObject @params, string? session, CancellationToken ct)
        {
            int id = Interlocked.Increment(ref _id);
            var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = @params };
            if (session != null) msg["sessionId"] = session;
            var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        }

        private async Task ReceiveLoop()
        {
            var buf = new byte[1 << 16];
            var ms = new MemoryStream();
            try
            {
                while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult r;
                    do { r = await _ws.ReceiveAsync(buf, _cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage && r.MessageType != WebSocketMessageType.Close);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    var node = JsonNode.Parse(ms.ToArray());
                    if (node?["id"] is JsonNode idNode && _pending.TryRemove(idNode.GetValue<int>(), out var tcs))
                    {
                        if (node["error"] is JsonNode e) tcs.TrySetException(new InvalidOperationException(e["message"]?.GetValue<string>() ?? "Browser error"));
                        else tcs.TrySetResult(node["result"] ?? new JsonObject());
                    }
                    else if (node?["method"]?.GetValue<string>() is { } method)
                    {
                        var session = node["sessionId"]?.GetValue<string>();
                        foreach (var (key, w) in _waiters)
                            if (w.method == method && (w.session == null || w.session == session) && w.match(node["params"]) && _waiters.TryRemove(key, out _))
                                w.tcs.TrySetResult();
                    }
                }
            }
            catch { }
            foreach (var p in _pending.Values) p.TrySetException(new InvalidOperationException("The browser connection closed."));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { if (_ws.State == WebSocketState.Open) await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _ws.Dispose();
            if (_loop != null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }
}
