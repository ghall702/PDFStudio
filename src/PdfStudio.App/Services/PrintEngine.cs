using System.Printing;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using PdfStudio.Core.Documents;
using PdfStudio.Core.Tools;

namespace PdfStudio.Services;

public sealed record PrintJobOptions
{
    public string Printer { get; init; } = "";
    /// <summary>Driver DEVMODE (from the print ticket and/or the manufacturer's dialog). Carries trays, finishing, duplex, colour…</summary>
    public byte[]? DevMode { get; init; }
    public PrintPlanOptions Plan { get; init; } = new();
    public PrintScaling Scaling { get; init; } = PrintScaling.FitToPrintableArea;
    public double CustomScalePercent { get; init; } = 100;
    public bool AutoRotate { get; init; } = true;
    public bool Grayscale { get; init; }
    public bool Annotations { get; init; } = true;
    public bool AsImage { get; init; }
    public int ImageDpi { get; init; } = 300;
    public int Copies { get; init; } = 1;
    public bool Collate { get; init; } = true;
    /// <summary>Copies made by the app (when the driver can't do copies itself).</summary>
    public bool ManualCopies { get; init; }
    public string JobName { get; init; } = "PDF Studio";
}

/// <summary>
/// Prints through GDI with the printer's DEVMODE, so every driver feature chosen in the manufacturer's dialog is
/// honoured. PDFium renders straight into the printer DC (vector output); "print as image" renders bitmaps at the
/// chosen resolution instead. Runs on a background thread; the caller gets progress and can cancel.
/// </summary>
public static class PrintEngine
{
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDC(string? driver, string device, string? output, IntPtr devMode);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern int StartDoc(IntPtr hdc, ref DOCINFO di);
    [DllImport("gdi32.dll")] private static extern int EndDoc(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int AbortDoc(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int StartPage(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int EndPage(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int index);
    [DllImport("gdi32.dll")] private static extern int SaveDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(IntPtr hdc, int saved);
    [DllImport("gdi32.dll")] private static extern int IntersectClipRect(IntPtr hdc, int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int StretchDIBits(IntPtr hdc, int x, int y, int w, int h, int sx, int sy, int sw, int sh, IntPtr bits, ref BITMAPINFOHEADER bmi, uint usage, uint rop);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool OpenPrinter(string name, out IntPtr h, IntPtr defaults);
    [DllImport("winspool.drv")] private static extern bool ClosePrinter(IntPtr h);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode)] private static extern int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string name, IntPtr outDm, IntPtr inDm, int mode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOCINFO { public int cbSize; public string lpszDocName; public string? lpszOutput; public string? lpszDatatype; public int fwType; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }

    private const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90, PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111, PHYSICALOFFSETX = 112, PHYSICALOFFSETY = 113;
    private const int DM_OUT_BUFFER = 2, DM_IN_PROMPT = 4, DM_IN_BUFFER = 8;

    /// <summary>Shows the manufacturer's advanced printer settings. Returns the updated DEVMODE (null if cancelled).</summary>
    public static byte[]? ShowDriverDialog(IntPtr owner, string printer, byte[]? devMode)
    {
        if (!OpenPrinter(printer, out var h, IntPtr.Zero)) return null;
        try
        {
            int size = DocumentProperties(owner, h, printer, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0) return null;
            var outBuf = Marshal.AllocHGlobal(size);
            var inBuf = IntPtr.Zero;
            try
            {
                if (devMode != null) { inBuf = Marshal.AllocHGlobal(Math.Max(size, devMode.Length)); Marshal.Copy(devMode, 0, inBuf, devMode.Length); }
                int r = DocumentProperties(owner, h, printer, outBuf, inBuf, DM_OUT_BUFFER | DM_IN_PROMPT | (devMode != null ? DM_IN_BUFFER : 0));
                if (r != 1) return null; // IDOK
                var result = new byte[size];
                Marshal.Copy(outBuf, result, 0, size);
                return result;
            }
            finally { Marshal.FreeHGlobal(outBuf); if (inBuf != IntPtr.Zero) Marshal.FreeHGlobal(inBuf); }
        }
        finally { ClosePrinter(h); }
    }

    public static byte[] TicketToDevMode(PrintQueue q, PrintTicket t)
    {
        using var c = new PrintTicketConverter(q.FullName, q.ClientPrintSchemaVersion);
        return c.ConvertPrintTicketToDevMode(t, BaseDevModeType.UserDefault);
    }

    public static PrintTicket DevModeToTicket(PrintQueue q, byte[] devMode)
    {
        using var c = new PrintTicketConverter(q.FullName, q.ClientPrintSchemaVersion);
        return c.ConvertDevModeToPrintTicket(devMode);
    }

    public static Task PrintAsync(PdfDocument doc, PrintJobOptions o, IProgress<(int done, int total, string status)>? progress, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { Print(doc, o, progress, ct); tcs.TrySetResult(); }
            catch (OperationCanceledException) { tcs.TrySetCanceled(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }) { IsBackground = true, Name = "Print job", Priority = ThreadPriority.BelowNormal };
        thread.Start();
        return tcs.Task;
    }

    private static void Print(PdfDocument doc, PrintJobOptions o, IProgress<(int, int, string)>? progress, CancellationToken ct)
    {
        var sheets = PrintPlanner.Plan(doc.PageCount, o.Plan);
        if (sheets.Count == 0) throw new InvalidOperationException("No pages to print.");
        var dm = IntPtr.Zero;
        if (o.DevMode != null) { dm = Marshal.AllocHGlobal(o.DevMode.Length); Marshal.Copy(o.DevMode, 0, dm, o.DevMode.Length); }
        var hdc = CreateDC("WINSPOOL", o.Printer, null, dm);
        if (dm != IntPtr.Zero) Marshal.FreeHGlobal(dm);
        if (hdc == IntPtr.Zero) throw new InvalidOperationException($"Couldn't connect to the printer “{o.Printer}”.");
        bool started = false;
        try
        {
            var di = new DOCINFO { cbSize = Marshal.SizeOf<DOCINFO>(), lpszDocName = o.JobName };
            if (StartDoc(hdc, ref di) <= 0) throw new InvalidOperationException("The printer refused the job.");
            started = true;
            int dpiX = GetDeviceCaps(hdc, LOGPIXELSX), dpiY = GetDeviceCaps(hdc, LOGPIXELSY);
            int printW = GetDeviceCaps(hdc, HORZRES), printH = GetDeviceCaps(hdc, VERTRES);
            int offX = GetDeviceCaps(hdc, PHYSICALOFFSETX), offY = GetDeviceCaps(hdc, PHYSICALOFFSETY);
            int paperW = GetDeviceCaps(hdc, PHYSICALWIDTH), paperH = GetDeviceCaps(hdc, PHYSICALHEIGHT);
            int copies = o.ManualCopies ? Math.Max(1, o.Copies) : 1;
            int total = sheets.Count * copies, done = 0;
            var order = o.Collate || copies == 1
                ? Enumerable.Range(0, copies).SelectMany(_ => sheets)
                : sheets.SelectMany(s => Enumerable.Repeat(s, copies));
            foreach (var sheet in order)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((done, total, $"Preparing print job — {done + 1} of {total} {(sheet.Pages.Length > 1 ? "sheets" : "pages")}"));
                if (StartPage(hdc) <= 0) throw new InvalidOperationException("The printer stopped accepting pages.");
                // Cells for n-up: split the printable area (device units, origin = printable top-left).
                int cols = sheet.Columns, rows = sheet.Rows;
                bool sheetLandscape = printW > printH;
                if (cols != rows && (cols > rows) != sheetLandscape) (cols, rows) = (rows, cols);
                int gap = cols * rows > 1 ? dpiX / 8 : 0;
                double cw = (printW - gap * (cols - 1)) / (double)cols, ch = (printH - gap * (rows - 1)) / (double)rows;
                for (int k = 0; k < sheet.Pages.Length; k++)
                {
                    int p = sheet.Pages[k];
                    if (p < 0) continue;
                    double cx = (k % cols) * (cw + gap), cy = (k / cols) * (ch + gap);
                    var info = doc.GetPage(p);
                    double pw = info.Width / 72.0 * dpiX, ph = info.Height / 72.0 * dpiY;
                    int rotate = 0;
                    if (o.AutoRotate && (pw > ph) != (cw > ch) && Math.Abs(pw - ph) > 1) { rotate = 1; (pw, ph) = (ph, pw); }
                    double s = o.Scaling switch
                    {
                        PrintScaling.ActualSize => 1,
                        PrintScaling.ShrinkOversized => Math.Min(1, Math.Min(cw / pw, ch / ph)),
                        PrintScaling.Custom => o.CustomScalePercent / 100,
                        _ => Math.Min(cw / pw, ch / ph),
                    };
                    if (cols * rows > 1 && o.Scaling == PrintScaling.ActualSize) s = Math.Min(cw / pw, ch / ph);
                    int w = (int)(pw * s), h = (int)(ph * s);
                    int x = (int)(cx + (cw - w) / 2), y = (int)(cy + (ch - h) / 2);
                    // Actual size centred on the physical paper, not just the printable area.
                    if (o.Scaling == PrintScaling.ActualSize && cols * rows == 1) { x = (paperW - w) / 2 - offX; y = (paperH - h) / 2 - offY; }
                    int saved = SaveDC(hdc);
                    IntersectClipRect(hdc, (int)cx, (int)cy, (int)(cx + cw), (int)(cy + ch));
                    try
                    {
                        if (o.AsImage) DrawAsImage(doc, p, hdc, x, y, w, h, rotate, o);
                        else
                        {
                            try { doc.RenderToDeviceContext(p, hdc, x, y, w, h, rotate, o.Grayscale, o.Annotations); }
                            catch when (AppServices.Settings.PrintAsImageFallback) { DrawAsImage(doc, p, hdc, x, y, w, h, rotate, o); }
                        }
                    }
                    finally { RestoreDC(hdc, saved); }
                }
                if (EndPage(hdc) <= 0) throw new InvalidOperationException("The printer stopped accepting pages.");
                done++;
                doc.MaybeRecycle(Core.Rendering.MemoryBudget.PdfiumRetainedBytes);
            }
            progress?.Report((total, total, "Sending to printer"));
            EndDoc(hdc);
            started = false;
            progress?.Report((total, total, "Print job submitted"));
        }
        catch
        {
            if (started) AbortDoc(hdc);
            throw;
        }
        finally { DeleteDC(hdc); }
    }

    private static void DrawAsImage(PdfDocument doc, int page, IntPtr hdc, int x, int y, int w, int h, int rotate, PrintJobOptions o)
    {
        var info = doc.GetPage(page);
        double scale = o.ImageDpi / 72.0;
        var opts = new RenderOptions { Flags = Core.Pdfium.Native.FlagPrinting | (o.Annotations ? Core.Pdfium.Native.FlagAnnot : 0) | (o.Grayscale ? Core.Pdfium.Native.FlagGrayscale : 0), Progressive = false };
        int bw = (int)(info.Width * scale), bh = (int)(info.Height * scale);
        using var buf = doc.Render(page, bw, bh, 0, 0, bw, bh, opts, Core.Pdfium.GatePriority.Background, default) ?? throw new OperationCanceledException();
        IntPtr bits = buf.Pointer;
        int width = buf.Width, height = buf.Height;
        PixelBuffer? rotated = null;
        if (rotate == 1)
        {
            rotated = PixelBuffer.Allocate(height, width);
            unsafe
            {
                uint* src = (uint*)buf.Pointer, dst = (uint*)rotated.Pointer;
                for (int yy = 0; yy < height; yy++) for (int xx = 0; xx < width; xx++) dst[xx * height + (height - 1 - yy)] = src[yy * width + xx];
            }
            bits = rotated.Pointer; (width, height) = (height, width);
        }
        try
        {
            var bmi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
            StretchDIBits(hdc, x, y, w, h, 0, 0, width, height, bits, ref bmi, 0, 0x00CC0020);
        }
        finally { rotated?.Dispose(); }
    }
}
