using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Rendering;
using PdfStudio.Dialogs;
using PdfStudio.Services;

namespace PdfStudio;

public partial class App : Application
{
    private static readonly Stopwatch Uptime = Stopwatch.StartNew();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        int bench = Array.FindIndex(args, a => a.Equals("--benchmark", StringComparison.OrdinalIgnoreCase));
        int selftest = Array.FindIndex(args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        if (selftest >= 0) bench = selftest; // same single-instance bypass
        int shots = Array.FindIndex(args, a => a.Equals("--screenshots", StringComparison.OrdinalIgnoreCase));
        if (shots >= 0) bench = shots;
        var files = args.Where(a => !a.StartsWith("--")).Where((a, i) => bench < 0 || Array.IndexOf(args, a) != bench + 1).ToArray();

        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => { CrashLog.Write(ev.ExceptionObject as Exception, "domain"); SnapshotAll(); };
        TaskScheduler.UnobservedTaskException += (_, ev) => { CrashLog.Write(ev.Exception, "task"); ev.SetObserved(); };

        if (bench < 0)
        {
            if (!SingleInstance.TryBecomePrimary())
            {
                if (SingleInstance.Forward(files)) { Shutdown(); return; }
            }
            else SingleInstance.Listen(a => Dispatcher.BeginInvoke(() => PdfStudio.MainWindow.Instance?.ActivateFromOtherInstance(a)));
        }

        AppServices.Initialize();
        ThemeService.Apply(AppServices.Settings.Theme);
        MemoryBudget.StartMonitoring();
        // Follow Windows' light/dark switch live when the theme is "System".
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, ev) =>
        {
            if (ev.Category == Microsoft.Win32.UserPreferenceCategory.General && AppServices.Settings.Theme == Core.Services.ThemeMode.System)
                Dispatcher.BeginInvoke(() => ThemeService.Apply(Core.Services.ThemeMode.System));
        };

        MainWindow w;
        try { w = new MainWindow(); }
        catch (Exception ex)
        {
            // Never leave a windowless process behind: it would hold the single-instance pipe and swallow every later launch.
            CrashLog.Write(ex, "startup");
            var inner = ex; while (inner.InnerException != null) inner = inner.InnerException;
            MessageBox.Show("PDF Studio couldn't start.\n\n" + inner.Message + "\n\nDetails were saved to " +
                System.IO.Path.Combine(Core.Services.AppSettings.LocalDataFolder, "Logs"), "PDF Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            Environment.Exit(1);
            return;
        }
        MainWindow = w;
        if (shots >= 0)
        {
            var outDir = shots + 1 < args.Length ? args[shots + 1] : "screenshots";
            var inputs = args.Skip(shots + 2).Where(a => !a.StartsWith("--")).ToList();
            w.ContentRendered += async (_, _) => await Screenshots.RunAsync(w, outDir, inputs);
            w.Show();
            return;
        }
        if (selftest >= 0)
        {
            var outPath = selftest + 1 < args.Length ? args[selftest + 1] : "selftest-results.json";
            w.ContentRendered += async (_, _) => await SelfTest.RunAsync(w, outPath);
            w.Show();
            return;
        }
        if (bench >= 0)
        {
            var target = bench + 1 < args.Length ? args[bench + 1] : null;
            string Opt(string name, string def) { int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }
            var bm = new BenchmarkRun(w, target, Opt("--out", "benchmark-results.json"), double.Parse(Opt("--seconds", "20"), System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(Opt("--speed", "3000"), System.Globalization.CultureInfo.InvariantCulture), Uptime);
            w.ContentRendered += async (_, _) => await bm.RunAsync();
            w.Show();
            return;
        }
        w.Show();
        w.ContentRendered += async (_, _) => await AfterFirstPaintAsync(w, files);
    }

    private static async Task AfterFirstPaintAsync(MainWindow w, string[] files)
    {
        await Task.Yield();
        var s = AppServices.Settings;
        // 1. Crash recovery: snapshots left by a process that didn't exit cleanly.
        if (s.CrashRecovery)
        {
            var orphans = await Task.Run(RecoveryService.Orphans);
            if (orphans.Count > 0)
            {
                var names = string.Join("\n", orphans.Select(o => "• " + o.name));
                if (Ui.Confirm("Recover unsaved changes?", $"PDF Studio closed unexpectedly. These documents had unsaved changes:\n\n{names}\n\nRecovered copies open as new documents — save them where you like.", "Recover", "Discard"))
                {
                    foreach (var (pdf, original, name) in orphans)
                        try
                        {
                            var doc = PdfDocument.OpenBytes(await File.ReadAllBytesAsync(pdf), null, name + " (recovered)");
                            doc.MarkDirty();
                            w.AddDocument(doc);
                        }
                        catch (Exception ex) { Ui.Error("Recovery", ex); }
                }
                foreach (var (pdf, _, _) in orphans) { try { File.Delete(pdf); File.Delete(pdf + ".json"); } catch { } }
            }
        }
        if (s.CheckForUpdates) _ = UpdateCheck.RunAsync(w);
        // 2. Files from the command line (Explorer “Open with”, default app), else the previous session's tabs.
        if (files.Length > 0) await w.OpenFilesAsync(files);
        else if (s.RestoreOpenTabs && s.OpenTabs.Count > 0)
        {
            var existing = s.OpenTabs.Where(File.Exists).ToList();
            if (existing.Count > 0) await w.OpenFilesAsync(existing);
        }
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Write(e.Exception, "ui");
        SnapshotAll();
        // A failure before the main window is on screen can't be recovered from: exit instead of lingering invisibly.
        if (PdfStudio.MainWindow.Instance is not { IsLoaded: true }) return;
        // Keep running unless the failure is in the process itself; the user's documents are snapshotted above.
        if (e.Exception is OutOfMemoryException or StackOverflowException or AccessViolationException) return;
        e.Handled = true;
        try { Ui.Message("Something went wrong", "PDF Studio hit an unexpected problem and recovered. If you were editing, your changes are safe — a recovery copy was saved.\n\n" + e.Exception.Message, "OK"); } catch { }
    }

    private static void SnapshotAll()
    {
        try
        {
            if (PdfStudio.MainWindow.Instance is not { } w) return;
            foreach (var d in w.Documents.ToList()) try { RecoveryService.Snapshot(d.Document); } catch { }
        }
        catch { }
    }
}

/// <summary>Local crash log: exception type, message and stack only — never document text, settings or keys.</summary>
public static class CrashLog
{
    public static void Write(Exception? ex, string source)
    {
        if (ex == null) return;
        try
        {
            var dir = System.IO.Path.Combine(Core.Services.AppSettings.LocalDataFolder, "Logs");
            Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.AppendLine($"{DateTime.Now:O} [{source}] PDF Studio {typeof(App).Assembly.GetName().Version} on {Environment.OSVersion}");
            for (var e = ex; e != null; e = e.InnerException)
                sb.AppendLine($"{e.GetType().FullName}: {Redact(e.Message)}").AppendLine(e.StackTrace);
            File.AppendAllText(System.IO.Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd}.log"), sb.ToString());
            foreach (var old in new DirectoryInfo(dir).GetFiles("crash-*.log").OrderByDescending(f => f.LastWriteTime).Skip(10)) old.Delete();
        }
        catch { }
    }

    /// <summary>Defensive: removes anything shaped like an API key from messages.</summary>
    public static string Redact(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"sk-[A-Za-z0-9_\-]{8,}", "sk-…redacted");
}

/// <summary>
/// <c>PDFStudio.exe --benchmark file.pdf [--out results.json] [--seconds 20] [--speed 3000]</c>: measures startup, idle
/// memory, time to first sharp page, scrolling frame times and page readiness, UI responsiveness, and peak memory, then exits.
/// Runs in the real app with the real WPF compositor, so its numbers are what a user sees on that machine.
/// </summary>
public sealed class BenchmarkRun
{
    private readonly MainWindow _w;
    private readonly string? _pdf;
    private readonly string _out;
    private readonly double _seconds, _speed;
    private readonly Stopwatch _uptime;
    private readonly Dictionary<string, object?> _r = new();

    public BenchmarkRun(MainWindow w, string? pdf, string output, double seconds, double speed, Stopwatch uptime)
    { _w = w; _pdf = pdf; _out = output; _seconds = seconds; _speed = speed; _uptime = uptime; }

    private static Process Me => Process.GetCurrentProcess();
    private static double Mb(long b) => Math.Round(b / 1048576.0, 1);

    private void Memory(string label)
    {
        var p = Me; p.Refresh();
        _r[label + "_working_set_mb"] = Mb(p.WorkingSet64);
        _r[label + "_private_mb"] = Mb(p.PrivateMemorySize64);
        _r[label + "_managed_mb"] = Mb(GC.GetTotalMemory(false));
    }

    public async Task RunAsync()
    {
        try
        {
            var start = Me.StartTime;
            _r["machine"] = $"{Environment.OSVersion}, {Environment.ProcessorCount} logical CPUs, {Mb(MemoryBudget.TotalPhysicalBytes)} MB RAM";
            _r["render_tier"] = RenderCapability.Tier >> 16;
            _r["startup_to_first_paint_ms"] = Math.Round((DateTime.Now - start).TotalMilliseconds);
            _r["startup_in_process_ms"] = _uptime.ElapsedMilliseconds;
            await Task.Delay(3000);
            Memory("idle_home");
            if (_pdf != null && File.Exists(_pdf))
            {
                var sw = Stopwatch.StartNew();
                await _w.OpenFilesAsync(new[] { _pdf });
                _r["open_ms"] = sw.ElapsedMilliseconds;
                var view = _w.CurrentView?.View;
                if (view != null)
                {
                    while (sw.ElapsedMilliseconds < 15000)
                    {
                        var q = view.VisibleQuality();
                        if (q.visible > 0 && q.exact == q.visible) break;
                        await Task.Delay(5);
                    }
                    _r["open_to_sharp_first_page_ms"] = sw.ElapsedMilliseconds;
                    _r["pages"] = view.Document?.PageCount;
                    await Task.Delay(3000);
                    Memory("idle_document");
                    await ScrollAsync(view, "scroll", _seconds, _speed);
                    Memory("after_scroll");
                    // Jump test: random far jumps, time until sharp.
                    var rnd = new Random(7);
                    var jumps = new List<double>();
                    for (int k = 0; k < 10 && view.Document != null; k++)
                    {
                        view.ScrollToPage(rnd.Next(view.Document.PageCount));
                        var js = Stopwatch.StartNew();
                        while (js.ElapsedMilliseconds < 5000) { var q = view.VisibleQuality(); if (q.visible > 0 && q.exact == q.visible) break; await Task.Delay(2); }
                        jumps.Add(js.Elapsed.TotalMilliseconds);
                    }
                    jumps.Sort();
                    _r["jump_to_sharp_median_ms"] = Math.Round(jumps[jumps.Count / 2]);
                    _r["jump_to_sharp_max_ms"] = Math.Round(jumps[^1]);
                    await Task.Delay(4000);
                    Memory("idle_after_use");
                }
            }
            var me = Me; me.Refresh();
            _r["peak_working_set_mb"] = Mb(me.PeakWorkingSet64);
            var st = AppServices.Hub.Scheduler.Stats;
            foreach (var pr in Enum.GetValues<RenderPriority>())
            {
                var (n, med, p95, max) = st.Summary(pr);
                if (n > 0) _r[$"render_{pr}_ms"] = new { count = n, median = Math.Round(med, 1), p95 = Math.Round(p95, 1), max = Math.Round(max, 1) };
            }
            _r["renders_cancelled"] = st.Cancelled;
        }
        catch (Exception ex) { _r["error"] = ex.ToString(); }
        File.WriteAllText(_out, JsonSerializer.Serialize(_r, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(_r.ContainsKey("error") ? 1 : 0);
    }

    private async Task ScrollAsync(Controls.PdfView view, string label, double seconds, double speed)
    {
        var frames = new List<double>(4096);
        int samples = 0, exactAll = 0, blankFrames = 0, standInFrames = 0;
        var latencies = new List<double>();
        var done = new TaskCompletionSource();
        TimeSpan last = TimeSpan.Zero;
        double dir = 1, elapsed = 0;
        void OnFrame(object? s, EventArgs e)
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (t == last) return;
            double dt = last == TimeSpan.Zero ? 16.7 : (t - last).TotalMilliseconds;
            last = t;
            if (frames.Count > 0 || dt < 100) frames.Add(dt);
            elapsed += dt / 1000;
            var before = view.OffsetY;
            view.ScrollBy(0, dir * speed * Math.Min(dt, 50) / 1000, false);
            if (Math.Abs(view.OffsetY - before) < 0.5) dir = -dir; // bounce at the ends
            var q = view.VisibleQuality();
            samples++;
            if (q.exact == q.visible) exactAll++; else if (q.blank > 0) blankFrames++; else standInFrames++;
            if (elapsed >= seconds) { CompositionTarget.Rendering -= OnFrame; done.TrySetResult(); }
        }
        // UI responsiveness probe: how long an input-priority message waits while scrolling and rendering.
        var probe = Task.Run(async () =>
        {
            while (!done.Task.IsCompleted)
            {
                var sw = Stopwatch.StartNew();
                await view.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
                lock (latencies) latencies.Add(sw.Elapsed.TotalMilliseconds);
                await Task.Delay(50);
            }
        });
        CompositionTarget.Rendering += OnFrame;
        await done.Task;
        await probe;
        var f = frames.OrderBy(x => x).ToArray();
        var l = latencies.OrderBy(x => x).ToArray();
        _r[label] = new Dictionary<string, object>
        {
            ["seconds"] = seconds, ["speed_dip_per_s"] = speed, ["frames"] = f.Length,
            ["avg_fps"] = Math.Round(1000 / f.Average(), 1),
            ["frame_ms_median"] = Math.Round(f[f.Length / 2], 2), ["frame_ms_p95"] = Math.Round(f[(int)(f.Length * 0.95)], 2),
            ["frame_ms_p99"] = Math.Round(f[(int)(f.Length * 0.99)], 2), ["frame_ms_max"] = Math.Round(f[^1], 2),
            ["frames_over_33ms"] = f.Count(x => x > 33.4),
            ["pct_frames_all_pages_sharp"] = Math.Round(100.0 * exactAll / Math.Max(1, samples), 2),
            ["pct_frames_with_stand_in"] = Math.Round(100.0 * standInFrames / Math.Max(1, samples), 2),
            ["pct_frames_with_blank_page"] = Math.Round(100.0 * blankFrames / Math.Max(1, samples), 2),
            ["input_latency_ms_median"] = l.Length > 0 ? Math.Round(l[l.Length / 2], 2) : 0,
            ["input_latency_ms_p99"] = l.Length > 0 ? Math.Round(l[(int)(l.Length * 0.99)], 2) : 0,
            ["input_latency_ms_max"] = l.Length > 0 ? Math.Round(l[^1], 2) : 0,
        };
    }
}

/// <summary>Once per day, asks GitHub for the latest release tag and shows a toast if it's newer. Sends nothing else.</summary>
public static class UpdateCheck
{
    public const string ReleasesPage = "https://github.com/ghall702/PDFStudio/releases";

    public static async Task RunAsync(MainWindow w)
    {
        try
        {
            var stamp = System.IO.Path.Combine(Core.Services.AppSettings.LocalDataFolder, "update-check.txt");
            if (File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < TimeSpan.FromDays(1)) return;
            await Task.Delay(TimeSpan.FromSeconds(15));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PDFStudio-UpdateCheck");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/ghall702/PDFStudio/releases/latest"));
            File.WriteAllText(stamp, DateTime.UtcNow.ToString("O"));
            var tag = doc.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            if (Version.TryParse(tag, out var latest) && latest > (typeof(App).Assembly.GetName().Version ?? new Version(0, 0)))
                w.ShowToast($"PDF Studio {latest} is available — Settings ▸ About & Updates", 8);
        }
        catch { } // offline, private repository or no releases: stay silent
    }
}

/// <summary>
/// <c>PDFStudio.exe --selftest out.json</c>: UI smoke test for CI on Windows. Checks the i ♡ tools registry and search,
/// renders the dashboard at several window widths and DPI scales (no horizontal overflow), opens every tool window and
/// the workflow builder, then exits with 0 only if everything passed.
/// </summary>
public static class SelfTest
{
    public static async Task RunAsync(MainWindow w, string output)
    {
        var results = new List<object>();
        bool allOk = true;
        void Check(string name, bool ok, string? detail = null) { results.Add(new { name, ok, detail }); allOk &= ok; }
        async Task Idle() { await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); }
        try
        {
            var tools = ToolSuite.All;
            Check("registry: unique ids", tools.Select(t => t.Id).Distinct().Count() == tools.Count);
            Check("registry: every category has tools", Enum.GetValues<SuiteCategory>().Where(c => c != SuiteCategory.Workflows).All(c => tools.Any(t => t.Category == c)));
            Check("registry: 32+ tools", tools.Count >= 32, tools.Count.ToString());
            foreach (var t in tools.Where(t => !t.Interactive && t.Id is not ("compare" or "scan")))
            {
                try { Dialogs.SuiteJobs.Get(t.Id); Check("job: " + t.Id, true); } catch (Exception ex) { Check("job: " + t.Id, false, ex.Message); }
            }
            foreach (var t in tools.Where(t => t.WorkflowStep != null)) Check("workflow step exists: " + t.Id, Core.Workflows.WorkflowSteps.Find(t.WorkflowStep!) != null);
            Check("search: compress", ToolSuite.Search("compress").FirstOrDefault()?.Id == "compress");
            var word = ToolSuite.Search("word").Select(t => t.Id).ToList();
            Check("search: word", word.Contains("pdf-to-word") && word.Contains("word-to-pdf"), string.Join(",", word));
            var images = ToolSuite.Search("images").Select(t => t.Id).ToList();
            Check("search: images", images.Contains("pdf-to-jpg") && images.Contains("jpg-to-pdf") && images.Contains("edit"), string.Join(",", images));

            w.OpenToolsDashboard();
            var dash = Views.ToolsDashboard.Find(w);
            foreach (var (width, scale) in new[] { (640.0, 1.0), (1024.0, 1.0), (1600.0, 1.0), (1024.0, 1.25), (800.0, 1.5) })
            {
                w.WindowState = WindowState.Normal;
                w.Width = width; w.Height = 820;
                if (dash != null) dash.LayoutTransform = scale == 1 ? Transform.Identity : new ScaleTransform(scale, scale);
                w.UpdateLayout(); await Idle(); await Task.Delay(150); w.UpdateLayout();
                var (right, viewport, cards) = dash?.Measurements() ?? (0, 0, 0);
                Check($"dashboard {width}px @{scale:P0}: nothing cut off horizontally", right <= viewport + 1, $"rightmost {right:0}, visible width {viewport:0}");
                Check($"dashboard {width}px @{scale:P0}: cards rendered", cards >= 30, cards.ToString());
            }
            if (dash != null) dash.LayoutTransform = Transform.Identity;
            foreach (var t in tools.Where(t => !t.Interactive && t.Id is not ("compare" or "scan")))
            {
                try
                {
                    var host = Dialogs.ToolHost.Create(new ToolLaunch(w, Array.Empty<string>(), null), t.Id);
                    host.Show(); await Idle(); host.Width = 480; host.UpdateLayout(); await Idle(); host.Close();
                    Check("tool window: " + t.Id, true);
                }
                catch (Exception ex) { Check("tool window: " + t.Id, false, ex.Message); }
            }
            try { Dialogs.WorkflowWindow.Open(w, null, Array.Empty<string>()); await Idle(); foreach (var win in Application.Current.Windows.OfType<Dialogs.WorkflowWindow>().ToList()) win.Close(); Check("workflow builder opens", true); }
            catch (Exception ex) { Check("workflow builder opens", false, ex.Message); }
        }
        catch (Exception ex) { Check("self-test crashed", false, ex.ToString()); }
        File.WriteAllText(output, JsonSerializer.Serialize(new { passed = allOk, results }, new JsonSerializerOptions { WriteIndented = true }));
        Environment.Exit(allOk ? 0 : 1);
    }
}

/// <summary>
/// <c>PDFStudio.exe --screenshots outDir sample1.pdf [sample2.pdf…]</c>: captures the main screens (light and dark) as
/// PNG files for the README and release page, then exits. Used by the release workflow on Windows.
/// </summary>
public static class Screenshots
{
    public static async Task RunAsync(MainWindow w, string outDir, IReadOnlyList<string> inputs)
    {
        int code = 0;
        string step = "start";
        Directory.CreateDirectory(outDir);
        var log = System.IO.Path.Combine(outDir, "progress.txt");
        void Step(string s) { step = s; try { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {s}\n"); } catch { } }
        // Watchdog: a hang anywhere (a dialog, a busy dispatcher) still ends the run and says where it stopped.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(180));
            try { File.WriteAllText(System.IO.Path.Combine(outDir, "error.txt"), "Timed out at step: " + step); } catch { }
            Environment.Exit(2);
        });
        try
        {
            async Task Idle(int ms = 400)
            {
                // ApplicationIdle can be starved by continuous rendering; never wait on it for more than 3 s.
                var idle = w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
                await Task.WhenAny(idle, Task.Delay(3000));
                await Task.Delay(ms);
            }
            void Save(Window win, string name)
            {
                Step("save " + name);
                win.UpdateLayout();
                var root = (FrameworkElement)win.Content;
                int pw = (int)Math.Ceiling(root.ActualWidth), ph = (int)Math.Ceiling(root.ActualHeight);
                // 2× pixels so the images stay sharp on high-DPI screens and in the README.
                const double scale = 2;
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(pw * scale), (int)(ph * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                // Paint the window background first (content may be transparent at the edges).
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen()) dc.DrawRectangle(win.Background ?? Brushes.White, null, new Rect(0, 0, pw, ph));
                rtb.Render(dv);
                rtb.Render(root);
                File.WriteAllBytes(System.IO.Path.Combine(outDir, name + ".png"), WpfBitmaps.ToPng(rtb));
                Step("saved " + name);
            }
            // Waits until every visible page shows its exact bitmap (not a stand-in or blank paper).
            async Task Sharp()
            {
                await Idle(300);
                var view = w.CurrentView?.View;
                for (int i = 0; i < 100 && view != null; i++) { var q = view.VisibleQuality(); if (q.visible > 0 && q.exact == q.visible) break; await Task.Delay(100); }
                await Idle(400);
            }
            ThemeService.Apply(Core.Services.ThemeMode.Light);
            w.WindowState = WindowState.Normal;
            w.Left = 0; w.Top = 0; w.Width = 1440; w.Height = 900;
            await Idle(800);
            Save(w, "01-home");

            // Sample document: a single input is used as is (under a friendly name); several are merged.
            string? sample = null;
            if (inputs.Count > 0)
            {
                sample = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Annual Review 2026.pdf");
                Step("prepare sample");
                if (inputs.Count == 1) File.Copy(inputs[0], sample, overwrite: true);
                else Core.Tools.PageTools.Merge(inputs, sample);
                Step("open");
                await Task.WhenAny(w.OpenFilesAsync(new[] { sample }), Task.Delay(20000));
                await Sharp();
                Save(w, "02-document");
                w.CurrentView?.SetMode(ViewModels.DocumentMode.Pages);
                await Idle(1500);
                Save(w, "03-page-grid");
                w.CurrentView?.SetMode(ViewModels.DocumentMode.Edit);
                await Sharp();
                Save(w, "04-edit-mode");
                w.CurrentView?.SetMode(ViewModels.DocumentMode.Read);
                await Sharp();
            }
            Step("dashboard"); w.OpenToolsDashboard();
            await Idle(1200);
            Save(w, "05-i-love-tools");

            if (sample != null)
            {
                Step("compress tool"); var host = Dialogs.ToolHost.Create(new ToolLaunch(w, new[] { sample }, w.LastDocument), "compress");
                host.Left = 60; host.Top = 40; host.Width = 1040; host.Height = 760;
                host.Show();
                await Idle(4000); // thumbnails + estimate
                Save(host, "06-tool-compress");
                host.Close();
                Step("watermark tool"); var wm = Dialogs.ToolHost.Create(new ToolLaunch(w, new[] { sample }, w.LastDocument), "watermark");
                wm.Width = 1040; wm.Height = 760; wm.Show();
                await Idle(3000);
                Save(wm, "07-tool-watermark");
                wm.Close();
            }
            Step("workflow"); Dialogs.WorkflowWindow.Open(w, Core.Workflows.WorkflowTemplates.BuiltIn[0], Array.Empty<string>());
            await Idle(1000);
            var wfw = Application.Current.Windows.OfType<Dialogs.WorkflowWindow>().FirstOrDefault();
            if (wfw != null) { wfw.Width = 1180; wfw.Height = 800; await Idle(600); Save(wfw, "08-workflow-builder"); wfw.Close(); }

            Step("settings"); var settings = new SettingsWindow("ai") { Owner = w, Width = 1000, Height = 720 };
            settings.Show(); await Idle(800);
            Save(settings, "09-settings");
            settings.Close();

            Step("dark"); ThemeService.Apply(Core.Services.ThemeMode.Dark);
            await Idle(800);
            Save(w, "10-i-love-tools-dark");
            if (w.LastDocument is { } doc) { w.Select(doc); await Sharp(); Save(w, "11-document-dark"); }
        }
        catch (Exception ex) { File.WriteAllText(System.IO.Path.Combine(outDir, "error.txt"), "Failed at step: " + step + "\n" + ex); code = 1; }
        Step("done");
        Environment.Exit(code);
    }
}
