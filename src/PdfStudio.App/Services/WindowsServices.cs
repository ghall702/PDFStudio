using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using PdfStudio.Core.Ocr;
using PdfStudio.Core.Services;
using SkiaSharp;

namespace PdfStudio.Services;

/// <summary>Secrets encrypted with DPAPI for the current Windows user (CurrentUser scope + app entropy).</summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PDFStudio.Secrets.v1");
    private static string PathFor(string name) => System.IO.Path.Combine(AppSettings.LocalDataFolder, "secrets", name + ".bin");

    public string? Get(string name)
    {
        try
        {
            var p = PathFor(name);
            if (!File.Exists(p)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), Entropy, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    public void Set(string name, string value)
    {
        var p = PathFor(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
    }

    public void Delete(string name) { try { File.Delete(PathFor(name)); } catch { } }
}

/// <summary>Windows' built-in offline OCR (Windows.Media.Ocr). Uses the OCR languages installed in Windows.</summary>
public sealed class WindowsOcrEngine : IOcrEngine
{
    public string Name => "Windows OCR";

    public bool IsAvailable
    {
        get { try { return Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Count > 0; } catch { return false; } }
    }

    public IReadOnlyList<string> Languages
    {
        get { try { return Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList(); } catch { return Array.Empty<string>(); } }
    }

    public async Task<OcrPageResult> RecognizeAsync(SKBitmap image, string language, CancellationToken ct)
    {
        var langs = Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages;
        var lang = langs.FirstOrDefault(l => l.LanguageTag.Equals(language, StringComparison.OrdinalIgnoreCase))
                   ?? langs.FirstOrDefault(l => l.LanguageTag.StartsWith(language.Split('-')[0], StringComparison.OrdinalIgnoreCase))
                   ?? langs.FirstOrDefault() ?? throw new InvalidOperationException("No OCR languages are installed in Windows (Settings ▸ Time & language ▸ Language).");
        var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(lang) ?? throw new InvalidOperationException("Windows OCR is not available.");
        // Windows OCR has a maximum image dimension; scale down if needed and map boxes back.
        double scale = Math.Min(1.0, Windows.Media.Ocr.OcrEngine.MaxImageDimension / (double)Math.Max(image.Width, image.Height));
        SKBitmap src = image;
        SKBitmap? scaled = null;
        if (scale < 1)
        {
            scaled = image.Resize(new SKImageInfo((int)(image.Width * scale), (int)(image.Height * scale), SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear));
            src = scaled;
        }
        try
        {
            var bytes = new byte[src.Width * src.Height * 4];
            using (var conv = src.ColorType == SKColorType.Bgra8888 ? null : src.Copy(SKColorType.Bgra8888))
                Marshal.Copy((conv ?? src).GetPixels(), bytes, 0, bytes.Length);
            using var sb = Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes),
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, src.Width, src.Height, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
            ct.ThrowIfCancellationRequested();
            var result = await engine.RecognizeAsync(sb).AsTask(ct);
            var words = new List<OcrWord>();
            int line = 0;
            foreach (var l in result.Lines)
            {
                foreach (var w in l.Words)
                {
                    var r = w.BoundingRect;
                    words.Add(new OcrWord(w.Text, (float)(r.X / scale), (float)(r.Y / scale), (float)(r.Width / scale), (float)(r.Height / scale), -1, line, 0));
                }
                line++;
            }
            return new OcrPageResult { ImageWidth = image.Width, ImageHeight = image.Height, Words = words, Engine = Name };
        }
        finally { scaled?.Dispose(); }
    }
}

/// <summary>Single instance: a second launch forwards its file arguments to the running app and exits.</summary>
public static class SingleInstance
{
    private static readonly string Id = "PDFStudio-" + Environment.UserName + "-" + Process.GetCurrentProcess().SessionId;
    private static Mutex? _mutex;

    public static bool TryBecomePrimary()
    {
        _mutex = new Mutex(true, Id, out bool created);
        return created;
    }

    public static bool Forward(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            using var w = new StreamWriter(client, Encoding.UTF8);
            w.WriteLine(args.Length == 0 ? "\u0001activate" : string.Join("\n", args.Select(a => System.IO.Path.GetFullPath(a))));
            return true;
        }
        catch { return false; }
    }

    public static void Listen(Action<string[]> onArgs)
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Id, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    using var r = new StreamReader(server, Encoding.UTF8);
                    var text = r.ReadToEnd();
                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    onArgs(lines.Length == 1 && lines[0] == "\u0001activate" ? Array.Empty<string>() : lines);
                }
                catch { Thread.Sleep(200); }
            }
        }) { IsBackground = true, Name = "Single instance" };
        t.Start();
    }
}

/// <summary>Light/dark theme: follows Windows unless the user picks one.</summary>
public static class ThemeService
{
    public static bool IsDark { get; private set; }

    public static bool SystemPrefersDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int v && v == 0; }
        catch { return false; }
    }

    public static void Apply(ThemeMode mode)
    {
        IsDark = mode == ThemeMode.Dark || mode == ThemeMode.System && SystemPrefersDark();
        var dicts = Application.Current.Resources.MergedDictionaries;
        var uri = new Uri($"pack://application:,,,/PDFStudio;component/Themes/Theme.{(IsDark ? "Dark" : "Light")}.xaml");
        var existing = dicts.FirstOrDefault(d => d.Source != null && d.Source.OriginalString.Contains("Theme."));
        var fresh = new ResourceDictionary { Source = uri };
        if (existing != null) dicts[dicts.IndexOf(existing)] = fresh; else dicts.Insert(0, fresh);
        foreach (Window w in Application.Current.Windows) WindowChrome.ApplyDarkTitleBar(w, IsDark);
    }
}

public static class WindowChrome
{
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Dark/light native title bar and Windows 11 rounded corners + Mica-less solid backdrop.</summary>
    public static void ApplyDarkTitleBar(Window w, bool dark)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        DwmSetWindowAttribute(h, 20, ref v, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        int round = 2;
        DwmSetWindowAttribute(h, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = round
    }
}

/// <summary>
/// File association and "default PDF app". Registers a ProgID and capabilities per user (no admin), then opens
/// Windows' Default Apps page for PDF Studio — Windows requires the user to confirm the default themselves.
/// </summary>
public static class DefaultAppService
{
    public const string ProgId = "PDFStudio.Document";
    public const string AppName = "PDF Studio";

    public static void RegisterPerUser()
    {
        var exe = Environment.ProcessPath!;
        using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            k.SetValue("", "PDF Document");
            k.SetValue("FriendlyTypeName", "PDF Document");
            using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "pdf-document.ico")}\"");
            using (var cmd = k.CreateSubKey(@"shell\open\command")) cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        using (var ow = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.pdf\OpenWithProgids")) ow.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
        using (var cap = Registry.CurrentUser.CreateSubKey(@"Software\PDF Studio\Capabilities"))
        {
            cap.SetValue("ApplicationName", AppName);
            cap.SetValue("ApplicationDescription", "View, edit, organise and convert PDF documents.");
            using var fa = cap.CreateSubKey("FileAssociations");
            fa.SetValue(".pdf", ProgId);
        }
        using (var reg = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications")) reg.SetValue(AppName, @"Software\PDF Studio\Capabilities");
        using (var app = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\PDFStudio.exe"))
        {
            app.SetValue("FriendlyAppName", AppName);
            using var st = app.CreateSubKey("SupportedTypes"); st.SetValue(".pdf", "");
            using var cmd = app.CreateSubKey(@"shell\open\command"); cmd.SetValue("", $"\"{exe}\" \"%1\"");
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
    }

    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

    public static bool IsDefault()
    {
        try
        {
            var v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\.pdf\UserChoice", "ProgId", null)
                    ?? Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice", "ProgId", null);
            return string.Equals(v as string, ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Opens Settings ▸ Default apps ▸ PDF Studio (Windows 11 deep link), where the user confirms.</summary>
    public static void OpenDefaultAppsSettings()
    {
        RegisterPerUser();
        try { Process.Start(new ProcessStartInfo($"ms-settings:defaultapps?registeredAppUser={Uri.EscapeDataString(AppName)}") { UseShellExecute = true }); }
        catch { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
    }
}

/// <summary>
/// Crash recovery: documents with unsaved edits are snapshotted to %LOCALAPPDATA% every 2 minutes (background
/// priority); on the next start, leftover snapshots are offered for recovery. Cleared after a normal save/close.
/// </summary>
public static class RecoveryService
{
    public static string Folder { get { var d = System.IO.Path.Combine(AppSettings.LocalDataFolder, "Recovery"); Directory.CreateDirectory(d); return d; } }

    public static string SnapshotPath(Core.Documents.PdfDocument doc) => System.IO.Path.Combine(Folder, $"{Environment.ProcessId}-{doc.Id}.pdf");

    public static void Snapshot(Core.Documents.PdfDocument doc)
    {
        if (!doc.IsDirty || doc.IsDisposed) return;
        // Huge documents: skip continuous snapshots (they would cost more than they protect); edits are still undoable.
        if (doc.FileSize > 300L << 20) return;
        var path = SnapshotPath(doc);
        doc.Save(path, new Core.Documents.SaveOptions { BecomeDocumentPath = false });
        File.WriteAllText(path + ".json", System.Text.Json.JsonSerializer.Serialize(new { doc.FilePath, doc.DisplayName, Saved = DateTime.Now }));
    }

    public static void Clear(Core.Documents.PdfDocument doc)
    {
        foreach (var f in new[] { SnapshotPath(doc), SnapshotPath(doc) + ".json" }) try { File.Delete(f); } catch { }
    }

    /// <summary>Snapshots left by processes that are no longer running.</summary>
    public static List<(string pdf, string? original, string name)> Orphans()
    {
        var list = new List<(string, string?, string)>();
        foreach (var json in Directory.EnumerateFiles(Folder, "*.pdf.json"))
        {
            var pdf = json[..^5];
            if (!File.Exists(pdf)) { try { File.Delete(json); } catch { } continue; }
            var pid = System.IO.Path.GetFileName(pdf).Split('-')[0];
            if (int.TryParse(pid, out var id) && id != Environment.ProcessId && IsRunning(id)) continue;
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(json));
                list.Add((pdf, node?["FilePath"]?.GetValue<string?>(), node?["DisplayName"]?.GetValue<string>() ?? "Document"));
            }
            catch { }
        }
        return list;
    }

    private static bool IsRunning(int pid) { try { return Process.GetProcessById(pid).ProcessName.StartsWith("PDFStudio", StringComparison.OrdinalIgnoreCase); } catch { return false; } }
}
