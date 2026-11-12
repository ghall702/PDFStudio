# Architecture

```
PDFStudio.exe (WPF, MVVM)                                      PdfStudio.Core (net8.0, no UI)
┌──────────────────────────────────────────┐            ┌──────────────────────────────────────────────┐
│ MainWindow  tabs · title bar · tasks      │            │ Pdfium/      P/Invoke · PdfiumGate (priority)  │
│ HomeView    recents · tools dashboard     │            │ Documents/   PdfDocument · pages · undo · text │
│ DocumentView viewer · grid · sidebars     │──uses──▶   │ Rendering/   RenderScheduler · BitmapCache ·   │
│   PdfView   page visuals + tiles          │            │              ViewportPlanner · MemoryBudget    │
│   PageGrid  virtualised thumbnails        │            │ Editing/     text · images · annotations ·     │
│   Tools     select/hand/annotate/edit/... │            │              redaction · forms · fonts         │
│ CopilotPanel · PresentationWizard         │            │ Tools/       compress · images · pages ·       │
│ Settings (14 pages) · Print · dialogs     │            │              security · compare · print plan   │
│ Services: RenderHub · PrintEngine ·       │            │ Ocr/  Conversion/  AI/  Presentation/          │
│   FinderService · DPAPI · Windows OCR ·   │            │ Services/    settings · background tasks       │
│   SingleInstance · Recovery · Theme       │            └──────────────────────────────────────────────┘
└──────────────────────────────────────────┘
```

The engine is a plain .NET 8 library. Everything that isn't UI is tested on real documents, on Linux and Windows.
The WPF app is a thin shell over it.

## PDFium access

- **Bindings:** hand-written, blittable P/Invoke (`Pdfium/Native.cs`). C `unsigned long` is mapped to `CULong`, so
  the same code is correct on Windows (32-bit) and Linux (64-bit).
- **One lock, with priorities:** PDFium is not thread-safe, so every call goes through `PdfiumGate`. The gate has
  three priority levels: Interactive (on-screen renders, UI queries), Prefetch, and Background (OCR, compression,
  export, AI text extraction, thumbnails). A waiting Interactive request always enters next.
  - Long background jobs call `YieldIfNeeded()` between pages.
  - Progressive rendering pauses (`RenderPause`) when someone of higher priority is waiting.
  - This is how *scrolling takes priority over OCR, compression, AI and thumbnails* is enforced. It is measured in
    [BENCHMARKS.md](BENCHMARKS.md): 528 background 300 dpi renders alongside a scroll test made no visible difference.
- **Reading files:** documents are read through a custom `FPDF_FILEACCESS` over `RandomAccess`, so an 800 MB file is
  never loaded into memory. The file is opened with `FileShare.ReadWrite|Delete` so atomic saves can replace it.

## Documents, pages and undo

- **Stable page identity:** `PdfDocument` keeps a page registry of `PageInfo` (a stable `Key` plus a `Version`).
  Moving, inserting or deleting pages never invalidates the cached bitmaps of other pages; an edit only bumps that
  page's `Version`.
- **Page handles:** at most 6 page handles are kept open (an LRU).
- **Undo:** snapshot-based. Before a content edit, the page is imported into a private "store" document. Undo swaps
  it back in. Page operations are inverse operations, and composite edits group steps.
- **Progressive page sizes:** when the viewer opens a file, only the first pages' sizes are read before the first
  paint. The rest are read at background priority, and the view re-lays out only if a size differs. This keeps a huge
  file on a hard disk or network share from waiting one seek per page. `GetPage` always returns the exact size.
- **Recycling:** PDFium caches parsed objects per document, and that memory grows as you visit pages. When a document
  has no in-memory edits and its estimated retained memory goes over a budget, it is closed and reopened in place
  (`MaybeRecycle`), between frames, on the idle housekeeping tick. Page keys survive this.
- **Saving:** atomic. The document is written to a temporary file in the same folder, flushed, then swapped in with
  `File.Replace`, keeping the original until the new file is complete.

## Rendering pipeline (the viewer)

1. **`PageLayout`:** page rectangles for the view mode (continuous, single, two-up, cover), plus fit-width and
   fit-page zoom.
2. **`ViewportPlanner`:** for the visible rectangle, works out which bitmaps are needed.
   - **Scale quantization:** scales are rounded to eighth-octave steps, so small zoom changes reuse bitmaps.
   - **Tiling:** pages larger than 6 MP on screen are tiled, with a low-resolution backing bitmap underneath.
   - **Prefetch:** always includes the next and previous page, then fills the rest of the prefetch budget.
3. **`RenderScheduler`:** a single render thread with a priority queue. Visible work goes before prefetch, and
   prefetch before thumbnails.
   - Stale requests are cancelled when you scroll away.
   - Renders write into native memory (`PixelBuffer`). That buffer is copied once into a WPF `BitmapSource`
     (`WpfBitmaps.FromBuffer`, Bgr32) and freed immediately, so there's no second full-resolution copy. SkiaSharp
     is only used for image processing, never in the display path.
4. **`BitmapCache`:** a byte-budgeted LRU (`MemoryBudget`).
   - Page bitmaps: 4% of RAM, clamped to 160–640 MB.
   - Thumbnails: 1.5% of RAM, clamped to 48–384 MB.
   - Both budgets drop to a third when system memory load nears the .NET high-load threshold (checked every 2 s), and the user can scale them in
     Settings ▸ Performance.
5. **`PdfView`:** each page is a `DrawingVisual`. Scrolling only changes one `TranslateTransform`, snapped to device
   pixels, so WPF's composition thread moves existing content and nothing is redrawn.
   - **Stand-ins:** until the exact bitmap arrives, the best cached bitmap of that page (any scale) or its thumbnail
     is drawn in its place, so pages are almost never blank.
   - **Input:** touchpad deltas are applied directly. Mouse-wheel notches are eased over about 110 ms, and
     `CompositionTarget.Rendering` is hooked only while animating, so an idle viewer costs no CPU.

## Optional features load on demand

The following are created on first use, not at start-up:

- the AI client and model catalogue
- OCR engines
- Office automation and LibreOffice discovery
- the presentation engine
- PDFsharp (compression and encryption)
- the Finder pipe

Reading a PDF touches none of them. The AI client is released when AI is turned off or the key changes.

## Editing

- **Text:** `TextEditor.GetBlocks` groups PDFium text objects into lines and paragraphs, keeping each run's font,
  size, colour and position. `ReplaceText` re-lays out the paragraph inside its original box and generates new
  text objects, with fonts chosen per character:
  1. the embedded subset font from the PDF, if it has the glyph;
  2. otherwise the same family installed on the PC;
  3. otherwise a matching substitute (serif, sans or mono; metric-compatible first);
  4. otherwise a wide-coverage font.

  Glyph coverage is checked with Skia before anything is embedded. The result is real, selectable text.
- **Images:** `ImageEditor` finds image objects with their matrices. It can replace an image (fitted to the frame,
  re-encoding only when necessary), crop, rotate, move, resize, delete, insert and export the original bytes.
- **Redaction** removes text objects and blanks image pixels under the mark (verified by re-extracting text and
  pixels). It doesn't just draw a box.

## Background tasks and safety

- **Background tasks:** `BackgroundTaskManager` runs long jobs (OCR, compression, conversion, export, AI, printing)
  with progress, cancellation, a concurrency limit and output links. The tasks popover in the title bar lists them.
- **Crash recovery:** edited documents under 300 MB are snapshotted every two minutes at background priority. After
  a crash, the next launch offers to recover them.
- **Crash logs:** contain only exception types, messages and stacks. Anything shaped like an API key is redacted.
- **Secrets:** the OpenAI key is encrypted with DPAPI (CurrentUser) under `%LOCALAPPDATA%\PDF Studio\secrets`. It
  is never written to settings, logs or crash reports.

## Windows integration

- **Single instance:** a second launch forwards its files to the running app over a per-user named pipe.
- **Theme:** follows Windows' light or dark setting live, including the DWM dark title bar.
- **Printing:** goes through GDI with the printer's own DEVMODE (`DocumentProperties` shows the manufacturer's
  dialog). PDFium renders vector output directly into the printer DC on a background thread.
- **Windows OCR:** `Windows.Media.Ocr` is the default OCR engine and needs no download. Tesseract is optional.
- **Finder for Windows:** see [FINDER.md](FINDER.md).
