using PdfStudio.Core.Pdfium;
using static PdfStudio.Core.Pdfium.Native;

namespace PdfStudio.Core.Documents;

public sealed partial class PdfDocument
{
    /// <summary>
    /// Renders a page into a Windows device context (printer DC) as vector output. <paramref name="rotate"/> is in
    /// quarter turns. Holds the gate at background priority so on-screen rendering keeps precedence.
    /// </summary>
    public void RenderToDeviceContext(int index, IntPtr hdc, int x, int y, int w, int h, int rotate, bool grayscale, bool annotations)
    {
        using var g = PdfiumGate.Enter(GatePriority.Background);
        var page = LoadPage(index);
        int flags = FlagPrinting | (annotations ? FlagAnnot : 0) | (grayscale ? FlagGrayscale : 0);
        FPDF_RenderPage(hdc, page, x, y, w, h, rotate, flags);
    }
}
