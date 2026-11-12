using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PdfStudio.Core.Conversion;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Pdfium;
using PdfStudio.Core.Rendering;
using SkiaSharp;

// PDF Studio engine benchmark.
//   gen-photos <out.pdf> <targetMB>     image-heavy PDF (distinct 3000×2000 JPEG per page)
//   gen-text   <out.pdf> <pages>        text-only PDF (fonts, many objects)
//   run        <file.pdf> [report.md]   open / first paint / 60 Hz scroll (idle and under background load) / memory
return args.FirstOrDefault() switch
{
    "gen-photos" => Gen.Photos(args[1], int.Parse(args[2])),
    "gen-text" => Gen.Text(args[1], int.Parse(args[2])),
    "run" => Bench.Run(args[1], args.Length > 2 ? args[2] : null),
    "mem" => Bench.MemoryGrowth(args[1], args.Contains("--recycle")),
    "latency" => Latency.Run(args[1], args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 8),
    _ => Usage(),
};

static int Usage() { Console.WriteLine("gen-photos <out> <MB> | gen-text <out> <pages> | run <pdf> [report.md] | mem <pdf> [--recycle] | latency <pdf> [ms per read]"); return 2; }

/// <summary>
/// Opening on slow storage: every read waits <c>ms</c> (≈ a hard-disk seek or a network round trip). Compares the
/// exact page registry (one read per page before first paint) with progressive opening (first pages only).
/// </summary>
static class Latency
{
    sealed class SlowSource : PdfStudio.Core.Pdfium.PdfByteSource
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _h;
        private readonly double _ms;
        public int Reads;
        public SlowSource(string path, double ms) { _h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess); _ms = ms; Length = RandomAccess.GetLength(_h); }
        public override long Length { get; }
        protected override int Read(long position, Span<byte> destination)
        {
            Interlocked.Increment(ref Reads);
            var until = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(_ms * System.Diagnostics.Stopwatch.Frequency / 1000);
            while (System.Diagnostics.Stopwatch.GetTimestamp() < until) Thread.SpinWait(50);
            return RandomAccess.Read(_h, destination, position);
        }
        public override void Dispose() { base.Dispose(); _h.Dispose(); }
    }

    public static int Run(string path, double ms)
    {
        PdfiumLibrary.EnsureInitialized();
        foreach (var progressive in new[] { false, true })
        {
            var src = new SlowSource(path, ms);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var doc = PdfDocument.OpenSourceForBenchmark(src, Path.GetFileNameWithoutExtension(path), progressive);
            double open = sw.Elapsed.TotalMilliseconds; int reads = src.Reads;
            using (var b = doc.Render(0, 1200, (int)(1200 * doc.Pages[0].Height / doc.Pages[0].Width), 0, 0, 1200, (int)(1200 * doc.Pages[0].Height / doc.Pages[0].Width), RenderOptions.Display, PdfStudio.Core.Pdfium.GatePriority.Interactive, default)) { }
            double first = sw.Elapsed.TotalMilliseconds;
            while (!doc.PageSizesComplete) Thread.Sleep(5);
            Console.WriteLine($"{(progressive ? "progressive" : "exact      ")}  {ms} ms/read: open {open,8:0} ms ({reads} reads)  first page sharp {first,8:0} ms  all page sizes known {sw.Elapsed.TotalMilliseconds,8:0} ms");

        }
        return 0;
    }
}

static class Gen
{
    public static int Photos(string path, int targetMb)
    {
        var sw = Stopwatch.StartNew();
        using var doc = PdfDocument.CreateNew();
        long bytes = 0; int page = 0;
        var rnd = new Random(7);
        while (bytes < targetMb * 1024L * 1024)
        {
            using var bmp = new SKBitmap(3000, 2000);
            using (var c = new SKCanvas(bmp))
            {
                using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(3000, 2000),
                    new[] { new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)), new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)) }, SKShaderTileMode.Clamp);
                using var paint = new SKPaint { Shader = shader };
                c.DrawRect(0, 0, 3000, 2000, paint);
                using var noise = SKShader.CreatePerlinNoiseFractalNoise(0.05f + page % 7 * 0.01f, 0.05f, 4, page);
                using var p2 = new SKPaint { Shader = noise, BlendMode = SKBlendMode.Overlay };
                c.DrawRect(0, 0, 3000, 2000, p2);
                using var font = new SKFont(SKTypeface.Default, 220);
                using var tp = new SKPaint { Color = SKColors.White };
                c.DrawText($"Page {page + 1}", 120, 400, font, tp);
            }
            using var img = SKImage.FromBitmap(bmp);
            var jpg = img.Encode(SKEncodedImageFormat.Jpeg, 93).ToArray();
            ImagesToPdf.AppendImagePage(doc, jpg, new ImagesToPdfOptions { Paper = PaperSize.A4, Orientation = ImagePageOrientation.Landscape, MarginPt = 24 });
            bytes += jpg.Length; page++;
            if (page % 25 == 0) Console.WriteLine($"  {page} pages, {bytes / 1048576} MB");
        }
        doc.Save(path, new SaveOptions { BecomeDocumentPath = false });
        Console.WriteLine($"Wrote {path}: {page} pages, {new FileInfo(path).Length / 1048576.0:0} MB in {sw.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }

    public static int Text(string path, int pages)
    {
        using var doc = PdfDocument.CreateNew();
        var words = "attendance curriculum assessment outdoor learning wellbeing safeguarding phonics numeracy forest school planning register".Split(' ');
        var rnd = new Random(3);
        for (int i = 0; i < pages; i++)
        {
            var sb = new StringBuilder();
            for (int l = 0; l < 48; l++)
            {
                for (int w = 0; w < 12; w++) sb.Append(words[rnd.Next(words.Length)]).Append(' ');
                sb.Append('\n');
            }
            doc.InsertBlankPage(i, 595, 842);
            PdfStudio.Core.Editing.TextEditor.AddText(doc, i, 56, 790, $"Section {i + 1}\n" + sb, "Helvetica", 10);
        }
        doc.Save(path, new SaveOptions { BecomeDocumentPath = false });
        Console.WriteLine($"Wrote {path}: {pages} pages, {new FileInfo(path).Length / 1048576.0:0.0} MB");
        return 0;
    }
}

static class Bench
{
    const double ViewW = 1536, ViewH = 864, DpiScale = 1.25; // 1920×1080 laptop at 125 %

    public static int Run(string path, string? reportPath)
    {
        var r = new Dictionary<string, object>();
        var proc = Process.GetCurrentProcess();
        PdfiumLibrary.EnsureInitialized();
        r["file"] = Path.GetFileName(path);
        r["fileMB"] = Math.Round(new FileInfo(path).Length / 1048576.0, 1);
        r["machine"] = $"{Environment.ProcessorCount} logical CPUs, {MemoryBudget.TotalPhysicalBytes / (1L << 30)} GB RAM, {Environment.OSVersion}";
        long baseline = Mem(proc);

        var sw = Stopwatch.StartNew();
        using var doc = PdfDocument.Open(path);
        r["openMs"] = sw.Elapsed.TotalMilliseconds;
        r["pages"] = doc.PageCount;
        r["memAfterOpenMB"] = MB(Mem(proc) - baseline);

        var pages = doc.Pages;
        double zoom = PageLayout.FitWidthZoom(pages, ViewW, ViewMode.Continuous);
        var layout = PageLayout.Build(pages, ViewMode.Continuous, zoom, ViewW);
        sw.Restart();
        var plan0 = ViewportPlanner.Plan(doc, doc.Id, pages, layout, new RectD(0, 0, ViewW, ViewH), DpiScale, 0);
        var first = plan0.Requests.First(q => q.priority == RenderPriority.Visible).key;
        using (var b = doc.Render(doc.IndexOf(first.PageKey), first.FullWidth, first.FullHeight, 0, 0, first.Width, first.Height, RenderOptions.Display, GatePriority.Interactive, default))
            r["firstPaintMs"] = sw.Elapsed.TotalMilliseconds + (double)r["openMs"];

        r["scrollIdle"] = Scroll(doc, layout, background: false);
        r["memAfterScrollMB"] = MB(Mem(proc) - baseline);
        r["scrollWithBackgroundLoad"] = Scroll(doc, layout, background: true);
        r["peakWorkingSetMB"] = MB(proc.PeakWorkingSet64);
        r["gateContentionMs"] = PdfiumGate.Contention.TotalMilliseconds;

        var json = JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        if (reportPath != null) File.WriteAllText(reportPath, json);
        return 0;
    }

    sealed class Cache
    {
        public readonly BitmapCache<PixelBuffer> Bitmaps = new(() => MemoryBudget.PageCacheBytes) { OnRemoved = b => b.Dispose() };
    }

    /// <summary>Scrolls the whole document at a fast wheel speed, frame by frame in real time.</summary>
    static Dictionary<string, object> Scroll(PdfDocument doc, PageLayout layout, bool background)
    {
        var sched = new RenderScheduler();
        var cache = new Cache();
        var owner = new object();
        var pages = doc.Pages;
        const double speed = 3000; // DIP per second ≈ 2–3 pages/s at fit width: brisk wheel scrolling
        double frameMs = 1000.0 / 60;
        double y = 0, maxY = Math.Min(layout.ExtentHeight - ViewH, speed * 20); // ≤ 20 s of scrolling
        int frames = 0, exact = 0, standIn = 0, blank = 0;
        var planMs = new List<double>();
        var firstSeen = new Dictionary<long, long>();
        var sharpLatency = new List<double>();
        using var bgCts = new CancellationTokenSource();
        int bgPages = 0;
        Thread? bg = null;
        if (background)
        {
            // Simulates OCR/compression: renders pages at 300 dpi continuously at Background priority.
            bg = new Thread(() =>
            {
                int i = doc.PageCount - 1;
                while (!bgCts.IsCancellationRequested)
                {
                    using var b = doc.RenderPage(i, 300 / 72.0, RenderOptions.Export, GatePriority.Background, bgCts.Token);
                    bgPages++; i = (i - 1 + doc.PageCount) % doc.PageCount;
                }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            bg.Start();
        }
        var clock = Stopwatch.StartNew();
        while (y <= maxY)
        {
            long t0 = Stopwatch.GetTimestamp();
            var vp = new RectD(0, y, ViewW, ViewH);
            var plan = ViewportPlanner.Plan(doc, doc.Id, pages, layout, vp, DpiScale, 0, speed);
            var wanted = plan.Requests.Select(q => q.key).ToHashSet();
            sched.CancelStale(owner, q => wanted.Contains(q.Key));
            foreach (var (key, prio, order) in plan.Requests)
            {
                if (cache.Bitmaps.Contains(key) || sched.IsPending(key)) continue;
                sched.Enqueue(new RenderRequest
                {
                    Key = key, Document = doc, Priority = prio, Order = order, Owner = owner,
                    Completed = (req, buf) => { if (buf != null) cache.Bitmaps.Add(req.Key, buf, req.Key.ByteCost); },
                });
            }
            // What would be on screen this frame?
            foreach (var d in plan.Pages)
            {
                var pk = pages[d.PageIndex].Key;
                firstSeen.TryAdd(pk, clock.ElapsedTicks);
                bool allExact = d.Tiles.All(t => cache.Bitmaps.Contains(t.Key));
                if (allExact)
                {
                    exact++;
                    if (firstSeen.TryGetValue(pk, out var seen) && seen >= 0)
                    { sharpLatency.Add((clock.ElapsedTicks - seen) * 1000.0 / Stopwatch.Frequency); firstSeen[pk] = -1; }
                }
                else if (cache.Bitmaps.TryGetAny(doc.Id, pk, k => 0, out _, out _)) standIn++;
                else blank++;
            }
            planMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            frames++;
            y += speed / 60;
            double target = frames * frameMs;
            var wait = target - clock.Elapsed.TotalMilliseconds;
            if (wait > 0) Thread.Sleep(TimeSpan.FromMilliseconds(wait));
        }
        bgCts.Cancel();
        bg?.Join(5000);
        sched.Dispose();
        var vis = sched.Stats.Summary(RenderPriority.Visible);
        var pre = sched.Stats.Summary(RenderPriority.Prefetch);
        sharpLatency.Sort(); planMs.Sort();
        var res = new Dictionary<string, object>
        {
            ["frames"] = frames,
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
            ["pageFramesExact"] = exact,
            ["pageFramesScaledStandIn"] = standIn,
            ["pageFramesBlank"] = blank,
            ["blankPct"] = Math.Round(100.0 * blank / Math.Max(1, exact + standIn + blank), 2),
            ["planMsMedian"] = Math.Round(planMs[planMs.Count / 2], 3),
            ["planMsP99"] = Math.Round(planMs[(int)(planMs.Count * 0.99)], 3),
            ["visibleRenderMs"] = new { vis.count, median = Math.Round(vis.median, 1), p95 = Math.Round(vis.p95, 1), max = Math.Round(vis.max, 1) },
            ["prefetchRenderMs"] = new { pre.count, median = Math.Round(pre.median, 1), p95 = Math.Round(pre.p95, 1) },
            ["timeToSharpMs"] = sharpLatency.Count == 0 ? new { median = 0.0, p95 = 0.0 } : new { median = Math.Round(sharpLatency[sharpLatency.Count / 2], 1), p95 = Math.Round(sharpLatency[(int)(sharpLatency.Count * 0.95)], 1) },
            ["cacheMB"] = MB(cache.Bitmaps.Bytes),
            ["cacheBudgetMB"] = MB(MemoryBudget.PageCacheBytes),
            ["backgroundPagesRendered300dpi"] = bgPages,
        };
        cache.Bitmaps.Clear();
        return res;
    }

    /// <summary>Working set while visiting every page (thumbnail-size renders) to find document-level retention.</summary>
    public static int MemoryGrowth(string path, bool recycle)
    {
        var proc = Process.GetCurrentProcess();
        long baseline = Mem(proc);
        using var doc = PdfDocument.Open(path);
        for (int i = 0; i < doc.PageCount; i++)
        {
            using (doc.RenderPage(i, 0.25, RenderOptions.Thumbnail, GatePriority.Background)) { }
            if (recycle) doc.MaybeRecycle(MemoryBudget.PdfiumRetainedBytes);
            if (i % 100 == 99) Console.WriteLine($"after {i + 1} pages: +{MB(Mem(proc) - baseline)} MB (recycled {doc.RecycleCount}×)");
        }
        doc.ReleasePageCache();
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine($"after closing page handles: +{MB(Mem(proc) - baseline)} MB");
        return 0;
    }

    static long Mem(Process p) { p.Refresh(); return p.WorkingSet64; }
    static double MB(long b) => Math.Round(b / 1048576.0, 1);
}
