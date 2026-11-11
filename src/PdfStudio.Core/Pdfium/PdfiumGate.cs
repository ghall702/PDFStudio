using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PdfStudio.Core.Pdfium;

public enum GatePriority { Background = 0, Prefetch = 1, Interactive = 2 }

/// <summary>
/// PDFium has global state and must only be entered by one thread at a time. This is a re-entrant lock with
/// priorities: an Interactive waiter (visible-page render, a click hit-test) is always admitted before Prefetch and
/// Background waiters, so long-running background work (compression, OCR, extraction) — which enters per page —
/// never makes scrolling wait for more than one page-sized slice of work.
/// </summary>
public static class PdfiumGate
{
    private static readonly object Sync = new();
    private static int _ownerThread;
    private static int _depth;
    private static readonly int[] Waiting = new int[3];
    private static long _contentionTicks;

    static PdfiumGate() => PdfiumLibrary.EnsureInitialized();

    /// <summary>True when someone more important than <paramref name="p"/> is waiting (background work should yield).</summary>
    public static bool HigherPriorityWaiting(GatePriority p)
    {
        for (int i = (int)p + 1; i < Waiting.Length; i++) if (Volatile.Read(ref Waiting[i]) > 0) return true;
        return false;
    }

    public static bool IsHeldByCurrentThread => Volatile.Read(ref _ownerThread) == Environment.CurrentManagedThreadId;

    /// <summary>Total time threads spent waiting for the gate (diagnostics).</summary>
    public static TimeSpan Contention => TimeSpan.FromTicks(Interlocked.Read(ref _contentionTicks));

    public static Scope Enter(GatePriority priority = GatePriority.Interactive, CancellationToken ct = default)
    {
        int me = Environment.CurrentManagedThreadId;
        lock (Sync)
        {
            if (_ownerThread == me) { _depth++; return new Scope(true); }
            long start = 0;
            Waiting[(int)priority]++;
            try
            {
                while (_ownerThread != 0 || HigherPriorityWaiting(priority))
                {
                    if (start == 0) start = Stopwatch.GetTimestamp();
                    ct.ThrowIfCancellationRequested();
                    Monitor.Wait(Sync, ct.CanBeCanceled ? 50 : Timeout.Infinite);
                }
            }
            finally { Waiting[(int)priority]--; }
            if (start != 0) Interlocked.Add(ref _contentionTicks, (long)(Stopwatch.GetElapsedTime(start).Ticks));
            _ownerThread = me;
            _depth = 1;
            return new Scope(true);
        }
    }

    private static void Exit()
    {
        lock (Sync)
        {
            if (_ownerThread != Environment.CurrentManagedThreadId) throw new SynchronizationLockException("PdfiumGate released by a thread that does not own it.");
            if (--_depth == 0) { _ownerThread = 0; Monitor.PulseAll(Sync); }
        }
    }

    /// <summary>Background helper: if a more important caller is waiting, let it run, then re-acquire.</summary>
    public static void YieldIfNeeded(GatePriority mine)
    {
        if (!HigherPriorityWaiting(mine) || !IsHeldByCurrentThread) return;
        int depth;
        lock (Sync)
        {
            depth = _depth;
            _depth = 0; _ownerThread = 0;
            Monitor.PulseAll(Sync);
        }
        Thread.Yield();
        Enter(mine); // depth 1, owned again
        lock (Sync) { _depth = depth; }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly bool _active;
        internal Scope(bool active) => _active = active;
        public void Dispose() { if (_active) Exit(); }
    }
}

public static class PdfiumLibrary
{
    private static int _initialized;
    private static readonly object InitLock = new();

    public static void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) == 1) return;
        lock (InitLock)
        {
            if (_initialized == 1) return;
            NativeLibraryResolver.Register();
            Native.FPDF_InitLibrary();
            Volatile.Write(ref _initialized, 1);
        }
    }

    public static string DescribeLastError() => (long)Native.FPDF_GetLastError().Value switch
    {
        Native.ErrSuccess => "Success",
        Native.ErrFile => "The file could not be found or opened.",
        Native.ErrFormat => "The file is not a PDF or is damaged.",
        Native.ErrPassword => "A password is required, or the password is incorrect.",
        Native.ErrSecurity => "The PDF uses an unsupported security scheme.",
        Native.ErrPage => "The page could not be found or has errors.",
        _ => "Unknown PDFium error.",
    };

    public static int LastError => (int)Native.FPDF_GetLastError().Value;
}

/// <summary>Finds pdfium next to the app or in runtimes/&lt;rid&gt;/native when the default probing misses it.</summary>
internal static class NativeLibraryResolver
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, asm, path) =>
            {
                if (name != "pdfium") return IntPtr.Zero;
                if (NativeLibrary.TryLoad(name, asm, path, out var h)) return h;
                var baseDir = AppContext.BaseDirectory;
                string file = OperatingSystem.IsWindows() ? "pdfium.dll" : OperatingSystem.IsMacOS() ? "libpdfium.dylib" : "libpdfium.so";
                string rid = (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsMacOS() ? "osx-" : "linux-")
                             + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
                foreach (var candidate in new[] { Path.Combine(baseDir, file), Path.Combine(baseDir, "runtimes", rid, "native", file) })
                    if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out h)) return h;
                return IntPtr.Zero;
            });
        }
        catch (InvalidOperationException) { /* a resolver was already set by the host */ }
    }
}
