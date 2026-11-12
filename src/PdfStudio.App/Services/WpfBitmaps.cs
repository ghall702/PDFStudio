using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfStudio.Core.Documents;

namespace PdfStudio.Services;

public static class WpfBitmaps
{
    /// <summary>
    /// Converts a PDFium render into a frozen WPF bitmap (one copy) and frees the native buffer immediately, so a
    /// rendered page exists in memory once. Bgr32: pages are opaque, so WPF can skip per-pixel alpha blending.
    /// </summary>
    public static BitmapSource FromBuffer(PixelBuffer buf, bool opaque = true)
    {
        try
        {
            var bmp = BitmapSource.Create(buf.Width, buf.Height, 96, 96, opaque ? PixelFormats.Bgr32 : PixelFormats.Bgra32, null, buf.Pointer, (int)buf.ByteCount, buf.Stride);
            bmp.Freeze();
            return bmp;
        }
        finally { buf.Dispose(); }
    }

    public static BitmapSource FromEncoded(byte[] data, int decodeWidth = 0)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth > 0) bi.DecodePixelWidth = decodeWidth;
        bi.StreamSource = new MemoryStream(data);
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    public static byte[] ToPng(BitmapSource src)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static long Cost(BitmapSource b) => (long)b.PixelWidth * b.PixelHeight * 4;
}
