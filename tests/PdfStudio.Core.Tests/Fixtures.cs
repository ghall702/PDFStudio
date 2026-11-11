using System.Text.RegularExpressions;
using PdfStudio.Core.Documents;
using SkiaSharp;

namespace PdfStudio.Core.Tests;

internal static class Fixtures
{
    public static string Root
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(System.IO.Path.Combine(dir, "tests", "assets"))) dir = System.IO.Path.GetDirectoryName(dir);
            return System.IO.Path.Combine(dir ?? throw new DirectoryNotFoundException("tests/assets"), "tests", "assets");
        }
    }

    public static string Path(string name) => System.IO.Path.Combine(Root, name);

    public static string OutputDir
    {
        get
        {
            var d = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Root)!, "..", "TestOutput");
            Directory.CreateDirectory(d);
            return System.IO.Path.GetFullPath(d);
        }
    }

    public static string Temp(string name) => System.IO.Path.Combine(OutputDir, name);

    public static string Squash(string s) => Regex.Replace(s, @"\s+", " ");

    public static unsafe void RenderPng(PdfDocument doc, int page, string name, double scale = 1.5)
    {
        using var buf = doc.RenderPage(page, scale, RenderOptions.Export)!;
        using var bmp = new SKBitmap();
        bmp.InstallPixels(new SKImageInfo(buf.Width, buf.Height, SKColorType.Bgra8888, SKAlphaType.Premul), buf.Pointer, buf.Stride);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Temp(name), data.ToArray());
    }

    /// <summary>Fraction of non-white pixels (a blank render would be ~0).</summary>
    public static unsafe double InkRatio(PdfDocument doc, int page)
    {
        using var buf = doc.RenderPage(page, 0.5, RenderOptions.Export)!;
        long ink = 0;
        byte* p = (byte*)buf.Pointer;
        for (long i = 0; i < (long)buf.Width * buf.Height; i++)
            if (p[i * 4] < 200 || p[i * 4 + 1] < 200 || p[i * 4 + 2] < 200) ink++;
        return ink / (double)(buf.Width * buf.Height);
    }
}
