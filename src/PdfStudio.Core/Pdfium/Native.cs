using System.Runtime.InteropServices;

namespace PdfStudio.Core.Pdfium;

// Raw PDFium bindings (bblanchon/pdfium-binaries, chromium/7xxx API). Only blittable types are used so calls
// are cheap. C "unsigned long" (32-bit on Windows, 64-bit on Linux) is bound as CULong; FPDF_DWORD is
// "unsigned long" too. Strings: FPDF_BYTESTRING = UTF-8/ASCII byte*, FPDF_WIDESTRING = UTF-16LE char*.
//
// PDFium is NOT thread-safe (it has global state), so every call must be made while holding PdfiumGate.

[StructLayout(LayoutKind.Sequential)]
public struct FsMatrix
{
    public float A, B, C, D, E, F;
    public FsMatrix(float a, float b, float c, float d, float e, float f) { A = a; B = b; C = c; D = d; E = e; F = f; }
    public static FsMatrix Identity => new(1, 0, 0, 1, 0, 0);
    public override string ToString() => $"[{A} {B} {C} {D} {E} {F}]";
}

[StructLayout(LayoutKind.Sequential)]
public struct FsRectF
{
    public float Left, Top, Right, Bottom;
    public FsRectF(float l, float t, float r, float b) { Left = l; Top = t; Right = r; Bottom = b; }
}

[StructLayout(LayoutKind.Sequential)]
public struct FsPointF { public float X, Y; public FsPointF(float x, float y) { X = x; Y = y; } }

[StructLayout(LayoutKind.Sequential)]
public struct FsSizeF { public float Width, Height; }

[StructLayout(LayoutKind.Sequential)]
public struct FsQuadPointsF { public float X1, Y1, X2, Y2, X3, Y3, X4, Y4; }

[StructLayout(LayoutKind.Sequential)]
public struct FpdfImageObjMetadata
{
    public uint Width, Height;
    public float HorizontalDpi, VerticalDpi;
    public uint BitsPerPixel;
    public int Colorspace;
    public int MarkedContentId;
}

/// <summary>FPDF_FILEACCESS: m_FileLen, m_GetBlock, m_Param.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FpdfFileAccess
{
    public CULong FileLen;
    public delegate* unmanaged<IntPtr, CULong, byte*, CULong, int> GetBlock;
    public IntPtr Param;
}

/// <summary>FPDF_FILEWRITE plus our own trailing GCHandle (PDFium passes the struct pointer back).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FpdfFileWriteEx
{
    public int Version;
    public delegate* unmanaged<FpdfFileWriteEx*, void*, CULong, int> WriteBlock;
    public IntPtr Handle;
}

/// <summary>IFSDK_PAUSE plus a GCHandle in the "user" slot.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FsdkPause
{
    public int Version;
    public delegate* unmanaged<FsdkPause*, int> NeedToPauseNow;
    public IntPtr User;
}

public static unsafe class Native
{
    private const string Lib = "pdfium";

    // ---- error codes / constants ----
    public const int ErrSuccess = 0, ErrUnknown = 1, ErrFile = 2, ErrFormat = 3, ErrPassword = 4, ErrSecurity = 5, ErrPage = 6;

    public const int BitmapGray = 1, BitmapBgr = 2, BitmapBgrx = 3, BitmapBgra = 4;

    // render flags
    public const int FlagAnnot = 0x01, FlagLcdText = 0x02, FlagNoNativeText = 0x04, FlagGrayscale = 0x08,
        FlagReverseByteOrder = 0x10, FlagConvertFillToStroke = 0x20, FlagDebugInfo = 0x80, FlagNoCatch = 0x100,
        FlagRenderLimitedImageCache = 0x200, FlagRenderForceHalftone = 0x400, FlagPrinting = 0x800,
        FlagRenderNoSmoothText = 0x1000, FlagRenderNoSmoothImage = 0x2000, FlagRenderNoSmoothPath = 0x4000;

    // progressive render status
    public const int RenderReady = 0, RenderToBeContinued = 1, RenderDone = 2, RenderFailed = 3;

    // save flags
    public const uint SaveIncremental = 1, SaveNoIncremental = 2, SaveRemoveSecurity = 3;

    // page object types
    public const int PageObjUnknown = 0, PageObjText = 1, PageObjPath = 2, PageObjImage = 3, PageObjShading = 4, PageObjForm = 5;

    // text render modes
    public const int TextRenderFill = 0, TextRenderInvisible = 3;

    // fonts
    public const int FontType1 = 1, FontTrueType = 2;

    // annotation subtypes
    public const int AnnotText = 1, AnnotLink = 2, AnnotFreeText = 3, AnnotLine = 4, AnnotSquare = 5, AnnotCircle = 6,
        AnnotPolygon = 7, AnnotPolyline = 8, AnnotHighlight = 9, AnnotUnderline = 10, AnnotSquiggly = 11,
        AnnotStrikeOut = 12, AnnotStamp = 13, AnnotCaret = 14, AnnotInk = 15, AnnotPopup = 16, AnnotFileAttachment = 17,
        AnnotWidget = 20, AnnotRedact = 28;

    public const int AnnotColor = 0, AnnotInteriorColor = 1;
    public const int AnnotFlagPrint = 1 << 2;
    public const int AnnotAppearanceNormal = 0;

    // form field types
    public const int FormFieldUnknown = 0, FormFieldPushButton = 1, FormFieldCheckBox = 2, FormFieldRadioButton = 3,
        FormFieldComboBox = 4, FormFieldListBox = 5, FormFieldTextField = 6, FormFieldSignature = 7;

    // path fill modes
    public const int FillNone = 0, FillAlternate = 1, FillWinding = 2;

    // search flags
    public const uint MatchCase = 1, MatchWholeWord = 2, Consecutive = 4;

    // action types
    public const uint ActionUnsupported = 0, ActionGoto = 1, ActionRemoteGoto = 2, ActionUri = 3, ActionLaunch = 4;

    // ---- library ----
    [DllImport(Lib)] public static extern void FPDF_InitLibrary();
    [DllImport(Lib)] public static extern void FPDF_DestroyLibrary();
    [DllImport(Lib)] public static extern CULong FPDF_GetLastError();

    // ---- documents ----
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadCustomDocument(FpdfFileAccess* access, byte* password);
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadMemDocument64(void* data, nuint size, byte* password);
    [DllImport(Lib)] public static extern IntPtr FPDF_CreateNewDocument();
    [DllImport(Lib)] public static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetFileVersion(IntPtr doc, int* version);
    [DllImport(Lib)] public static extern CULong FPDF_GetDocPermissions(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetSecurityHandlerRevision(IntPtr doc);
    [DllImport(Lib)] public static extern CULong FPDF_GetMetaText(IntPtr doc, byte* tag, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern CULong FPDF_GetPageLabel(IntPtr doc, int index, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDF_GetPageSizeByIndexF(IntPtr doc, int index, FsSizeF* size);
    [DllImport(Lib)] public static extern int FPDF_GetSignatureCount(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetFormType(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_SaveAsCopy(IntPtr doc, FpdfFileWriteEx* writer, CULong flags);
    [DllImport(Lib)] public static extern int FPDF_SaveWithVersion(IntPtr doc, FpdfFileWriteEx* writer, CULong flags, int version);

    // ---- pages ----
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport(Lib)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Lib)] public static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport(Lib)] public static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport(Lib)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFPage_SetRotation(IntPtr page, int rotate);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_New(IntPtr doc, int index, double width, double height);
    [DllImport(Lib)] public static extern void FPDFPage_Delete(IntPtr doc, int index);
    [DllImport(Lib)] public static extern int FPDF_MovePages(IntPtr doc, int* indices, CULong len, int destIndex);
    [DllImport(Lib)] public static extern int FPDF_ImportPagesByIndex(IntPtr dest, IntPtr src, int* indices, CULong length, int index);
    [DllImport(Lib)] public static extern int FPDF_ImportPages(IntPtr dest, IntPtr src, byte* pageRange, int index);
    [DllImport(Lib)] public static extern IntPtr FPDF_ImportNPagesToOne(IntPtr src, float outWidth, float outHeight, nuint numX, nuint numY);
    [DllImport(Lib)] public static extern int FPDF_CopyViewerPreferences(IntPtr dest, IntPtr src);
    [DllImport(Lib)] public static extern int FPDFPage_GenerateContent(IntPtr page);
    [DllImport(Lib)] public static extern int FPDFPage_CountObjects(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [DllImport(Lib)] public static extern void FPDFPage_InsertObject(IntPtr page, IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPage_InsertObjectAtIndex(IntPtr page, IntPtr obj, nuint index);
    [DllImport(Lib)] public static extern int FPDFPage_RemoveObject(IntPtr page, IntPtr obj);
    [DllImport(Lib)] public static extern void FPDFPage_SetMediaBox(IntPtr page, float l, float b, float r, float t);
    [DllImport(Lib)] public static extern void FPDFPage_SetCropBox(IntPtr page, float l, float b, float r, float t);
    [DllImport(Lib)] public static extern int FPDFPage_GetMediaBox(IntPtr page, float* l, float* b, float* r, float* t);
    [DllImport(Lib)] public static extern int FPDFPage_GetCropBox(IntPtr page, float* l, float* b, float* r, float* t);
    [DllImport(Lib)] public static extern int FPDFPage_TransFormWithClip(IntPtr page, FsMatrix* matrix, FsRectF* clip);
    [DllImport(Lib)] public static extern int FPDFPage_Flatten(IntPtr page, int flag);
    [DllImport(Lib)] public static extern int FPDFPage_HasTransparency(IntPtr page);

    // ---- bitmaps & rendering ----
    [DllImport(Lib)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);
    [DllImport(Lib)] public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, CULong color);
    [DllImport(Lib)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Lib)] public static extern void* FPDFBitmap_GetBuffer(IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFBitmap_GetWidth(IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFBitmap_GetHeight(IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFBitmap_GetStride(IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFBitmap_GetFormat(IntPtr bitmap);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    /// <summary>Windows builds only: renders a page into a GDI device context (vector output for printing).</summary>
    [DllImport(Lib)] public static extern void FPDF_RenderPage(IntPtr hdc, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmapWithMatrix(IntPtr bitmap, IntPtr page, FsMatrix* matrix, FsRectF* clip, int flags);
    [DllImport(Lib)] public static extern int FPDF_RenderPageBitmap_Start(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags, FsdkPause* pause);
    [DllImport(Lib)] public static extern int FPDF_RenderPageBitmapWithColorScheme_Start(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags, void* colorScheme, FsdkPause* pause);
    [DllImport(Lib)] public static extern int FPDF_RenderPage_Continue(IntPtr page, FsdkPause* pause);
    [DllImport(Lib)] public static extern void FPDF_RenderPage_Close(IntPtr page);
    [DllImport(Lib)] public static extern int FPDF_DeviceToPage(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int deviceX, int deviceY, double* pageX, double* pageY);
    [DllImport(Lib)] public static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, int* deviceX, int* deviceY);

    // ---- page objects ----
    [DllImport(Lib)] public static extern int FPDFPageObj_GetType(IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, float* l, float* b, float* r, float* t);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetMatrix(IntPtr obj, FsMatrix* m);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetMatrix(IntPtr obj, FsMatrix* m);
    [DllImport(Lib)] public static extern void FPDFPageObj_Transform(IntPtr obj, double a, double b, double c, double d, double e, double f);
    [DllImport(Lib)] public static extern void FPDFPageObj_Destroy(IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPageObj_HasTransparency(IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetFillColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetFillColor(IntPtr obj, uint* r, uint* g, uint* b, uint* a);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetStrokeColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetStrokeWidth(IntPtr obj, float width);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_NewImageObj(IntPtr doc);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_NewTextObj(IntPtr doc, byte* font, float size);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr doc, IntPtr font, float size);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateNewRect(float x, float y, float w, float h);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateNewPath(float x, float y);
    [DllImport(Lib)] public static extern int FPDFPath_MoveTo(IntPtr path, float x, float y);
    [DllImport(Lib)] public static extern int FPDFPath_LineTo(IntPtr path, float x, float y);
    [DllImport(Lib)] public static extern int FPDFPath_BezierTo(IntPtr path, float x1, float y1, float x2, float y2, float x3, float y3);
    [DllImport(Lib)] public static extern int FPDFPath_Close(IntPtr path);
    [DllImport(Lib)] public static extern int FPDFPath_SetDrawMode(IntPtr path, int fillMode, int stroke);
    [DllImport(Lib)] public static extern int FPDFFormObj_CountObjects(IntPtr form);
    [DllImport(Lib)] public static extern IntPtr FPDFFormObj_GetObject(IntPtr form, CULong index);

    // ---- text objects & fonts ----
    [DllImport(Lib)] public static extern int FPDFText_SetText(IntPtr textObj, char* text);
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadFont(IntPtr doc, byte* data, uint size, int fontType, int cid);
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadStandardFont(IntPtr doc, byte* font);
    [DllImport(Lib)] public static extern void FPDFFont_Close(IntPtr font);
    [DllImport(Lib)] public static extern int FPDFTextObj_GetFontSize(IntPtr text, float* size);
    [DllImport(Lib)] public static extern IntPtr FPDFTextObj_GetFont(IntPtr text);
    [DllImport(Lib)] public static extern CULong FPDFTextObj_GetText(IntPtr textObj, IntPtr textPage, char* buffer, CULong length);
    [DllImport(Lib)] public static extern int FPDFTextObj_GetTextRenderMode(IntPtr text);
    [DllImport(Lib)] public static extern int FPDFTextObj_SetTextRenderMode(IntPtr text, int mode);
    [DllImport(Lib)] public static extern nuint FPDFFont_GetBaseFontName(IntPtr font, byte* buffer, nuint length);
    [DllImport(Lib)] public static extern nuint FPDFFont_GetFamilyName(IntPtr font, byte* buffer, nuint length);
    [DllImport(Lib)] public static extern int FPDFFont_GetIsEmbedded(IntPtr font);
    [DllImport(Lib)] public static extern int FPDFFont_GetFlags(IntPtr font);
    [DllImport(Lib)] public static extern int FPDFFont_GetWeight(IntPtr font);
    [DllImport(Lib)] public static extern int FPDFFont_GetItalicAngle(IntPtr font, int* angle);
    [DllImport(Lib)] public static extern int FPDFFont_GetGlyphWidth(IntPtr font, uint glyph, float fontSize, float* width);
    [DllImport(Lib)] public static extern IntPtr FPDFFont_GetGlyphPath(IntPtr font, uint glyph, float fontSize);

    // ---- image objects ----
    [DllImport(Lib)] public static extern int FPDFImageObj_LoadJpegFileInline(IntPtr* pages, int count, IntPtr imageObj, FpdfFileAccess* access);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetBitmap(IntPtr* pages, int count, IntPtr imageObj, IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetMatrix(IntPtr imageObj, double a, double b, double c, double d, double e, double f);
    [DllImport(Lib)] public static extern IntPtr FPDFImageObj_GetBitmap(IntPtr imageObj);
    [DllImport(Lib)] public static extern IntPtr FPDFImageObj_GetRenderedBitmap(IntPtr doc, IntPtr page, IntPtr imageObj);
    [DllImport(Lib)] public static extern CULong FPDFImageObj_GetImageDataDecoded(IntPtr imageObj, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern CULong FPDFImageObj_GetImageDataRaw(IntPtr imageObj, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFImageObj_GetImageFilterCount(IntPtr imageObj);
    [DllImport(Lib)] public static extern CULong FPDFImageObj_GetImageFilter(IntPtr imageObj, int index, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFImageObj_GetImageMetadata(IntPtr imageObj, IntPtr page, FpdfImageObjMetadata* metadata);
    [DllImport(Lib)] public static extern int FPDFImageObj_GetImagePixelSize(IntPtr imageObj, uint* width, uint* height);

    // ---- text pages ----
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFText_ClosePage(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_CountChars(IntPtr textPage);
    [DllImport(Lib)] public static extern uint FPDFText_GetUnicode(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern int FPDFText_IsGenerated(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern double FPDFText_GetFontSize(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern CULong FPDFText_GetFontInfo(IntPtr textPage, int index, void* buffer, CULong buflen, int* flags);
    [DllImport(Lib)] public static extern int FPDFText_GetFontWeight(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern int FPDFText_GetFillColor(IntPtr textPage, int index, uint* r, uint* g, uint* b, uint* a);
    [DllImport(Lib)] public static extern int FPDFText_GetCharBox(IntPtr textPage, int index, double* left, double* right, double* bottom, double* top);
    [DllImport(Lib)] public static extern int FPDFText_GetLooseCharBox(IntPtr textPage, int index, FsRectF* rect);
    [DllImport(Lib)] public static extern int FPDFText_GetCharOrigin(IntPtr textPage, int index, double* x, double* y);
    [DllImport(Lib)] public static extern int FPDFText_GetMatrix(IntPtr textPage, int index, FsMatrix* matrix);
    [DllImport(Lib)] public static extern int FPDFText_GetCharIndexAtPos(IntPtr textPage, double x, double y, double xTolerance, double yTolerance);
    [DllImport(Lib)] public static extern int FPDFText_GetText(IntPtr textPage, int start, int count, char* result);
    [DllImport(Lib)] public static extern int FPDFText_CountRects(IntPtr textPage, int start, int count);
    [DllImport(Lib)] public static extern int FPDFText_GetRect(IntPtr textPage, int rectIndex, double* left, double* top, double* right, double* bottom);
    [DllImport(Lib)] public static extern IntPtr FPDFText_GetTextObject(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern IntPtr FPDFText_FindStart(IntPtr textPage, char* findWhat, CULong flags, int startIndex);
    [DllImport(Lib)] public static extern int FPDFText_FindNext(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchResultIndex(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchCount(IntPtr handle);
    [DllImport(Lib)] public static extern void FPDFText_FindClose(IntPtr handle);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_LoadWebLinks(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFLink_CountWebLinks(IntPtr links);
    [DllImport(Lib)] public static extern int FPDFLink_GetURL(IntPtr links, int index, char* buffer, int buflen);
    [DllImport(Lib)] public static extern int FPDFLink_CountRects(IntPtr links, int index);
    [DllImport(Lib)] public static extern int FPDFLink_GetRect(IntPtr links, int linkIndex, int rectIndex, double* l, double* t, double* r, double* b);
    [DllImport(Lib)] public static extern void FPDFLink_CloseWebLinks(IntPtr links);

    // ---- bookmarks, destinations, links ----
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern CULong FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetDest(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);
    [DllImport(Lib)] public static extern int FPDFDest_GetDestPageIndex(IntPtr doc, IntPtr dest);
    [DllImport(Lib)] public static extern int FPDFDest_GetLocationInPage(IntPtr dest, int* hasX, int* hasY, int* hasZoom, float* x, float* y, float* zoom);
    [DllImport(Lib)] public static extern CULong FPDFAction_GetType(IntPtr action);
    [DllImport(Lib)] public static extern IntPtr FPDFAction_GetDest(IntPtr doc, IntPtr action);
    [DllImport(Lib)] public static extern CULong FPDFAction_GetURIPath(IntPtr doc, IntPtr action, void* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFLink_Enumerate(IntPtr page, int* startPos, IntPtr* linkAnnot);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetDest(IntPtr doc, IntPtr link);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetAction(IntPtr link);
    [DllImport(Lib)] public static extern int FPDFLink_GetAnnotRect(IntPtr link, FsRectF* rect);

    // ---- extra (i ♡ tools) ----
    [DllImport(Lib)] public static extern int FPDFText_GetBoundedText(IntPtr textPage, double left, double top, double right, double bottom, char* buffer, int buflen);
    [DllImport(Lib)] public static extern int FPDFPath_CountSegments(IntPtr path);
    [DllImport(Lib)] public static extern int FPDFPath_GetDrawMode(IntPtr path, int* fillmode, int* stroke);
    [DllImport(Lib)] public static extern int FPDFAnnot_HasKey(IntPtr annot, byte* key);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetFlags(IntPtr annot);

    // ---- annotations ----
    [DllImport(Lib)] public static extern IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);
    [DllImport(Lib)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFPage_GetAnnotIndex(IntPtr page, IntPtr annot);
    [DllImport(Lib)] public static extern void FPDFPage_CloseAnnot(IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFPage_RemoveAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetSubtype(IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetColor(IntPtr annot, int type, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetColor(IntPtr annot, int type, uint* r, uint* g, uint* b, uint* a);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, FsQuadPointsF* quad);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetRect(IntPtr annot, FsRectF* rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetRect(IntPtr annot, FsRectF* rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_AddInkStroke(IntPtr annot, FsPointF* points, nuint count);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetStringValue(IntPtr annot, byte* key, char* value);
    [DllImport(Lib)] public static extern CULong FPDFAnnot_GetStringValue(IntPtr annot, byte* key, char* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetFlags(IntPtr annot, int flags);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetBorder(IntPtr annot, float hRadius, float vRadius, float width);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendObject(IntPtr annot, IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetURI(IntPtr annot, byte* uri);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetAP(IntPtr annot, int mode, char* value);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetFormFieldType(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetFormFieldFlags(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern CULong FPDFAnnot_GetFormFieldName(IntPtr form, IntPtr annot, char* buffer, CULong buflen);
    [DllImport(Lib)] public static extern CULong FPDFAnnot_GetFormFieldValue(IntPtr form, IntPtr annot, char* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetOptionCount(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern CULong FPDFAnnot_GetOptionLabel(IntPtr form, IntPtr annot, int index, char* buffer, CULong buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_IsOptionSelected(IntPtr form, IntPtr annot, int index);
    [DllImport(Lib)] public static extern int FPDFAnnot_IsChecked(IntPtr form, IntPtr annot);

    // ---- interactive forms ----
    [DllImport(Lib)] public static extern IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr doc, void* formInfo);
    [DllImport(Lib)] public static extern void FPDFDOC_ExitFormFillEnvironment(IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnAfterLoadPage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnBeforeClosePage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FPDF_FFLDraw(IntPtr form, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern int FORM_SetFocusedAnnot(IntPtr form, IntPtr annot);
    [DllImport(Lib)] public static extern int FORM_ForceToKillFocus(IntPtr form);
    [DllImport(Lib)] public static extern int FORM_SelectAllText(IntPtr form, IntPtr page);
    [DllImport(Lib)] public static extern void FORM_ReplaceSelection(IntPtr form, IntPtr page, char* text);
    [DllImport(Lib)] public static extern int FORM_SetIndexSelected(IntPtr form, IntPtr page, int index, int selected);
    [DllImport(Lib)] public static extern int FORM_OnLButtonDown(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonUp(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightColor(IntPtr form, int fieldType, CULong color);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightAlpha(IntPtr form, byte alpha);
}
