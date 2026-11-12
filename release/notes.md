## PDF Studio for Windows 1.0.1

**Fixes 1.0.0, which installed but wouldn't open.** The main window's icon wasn't compiled into the app, so the window
failed to load, and the app kept running invisibly. Every later launch, including opening a PDF, was handed to that
invisible copy. If you installed 1.0.0, end any `PDFStudio.exe` in Task Manager, then run this installer over it.

Startup failures now show an error message and exit instead of hiding. Every release build is also launched on
Windows with a PDF and must open a window, or the release isn't published.

A native Windows 11 PDF editor with the feel of PDF Expert for macOS. Built with WPF, .NET 8 and PDFium. No Electron,
no web view.

### Download

| Your PC | Installer |
|---|---|
| Most Windows PCs (Intel/AMD) | **PDFStudio-Setup-…-x64.exe** |
| Windows on ARM (Snapdragon, Surface Pro X…) | **PDFStudio-Setup-…-arm64.exe** |

1. Download the installer for your PC from the **Assets** list below.
2. Run it. It installs for your user account only, so no admin prompt (an *all users* option is offered).
3. Optional: tick **Choose PDF Studio as the default PDF app**. Windows then opens Settings so you can confirm it.

Requires Windows 10 2004 or later; Windows 11 recommended. Everything is included, so you don't need to install
.NET.

**The installer isn't code-signed yet.** Windows SmartScreen may say *“Windows protected your PC”*. Choose **More
info ▸ Run anyway**.

### Highlights

- **Viewer:**
  - smooth scrolling, pinch and Ctrl-wheel zoom, a thumbnail page grid
  - very large files: an 800 MB PDF shows its first page in about 0.1 s, or 0.4 s on a hard disk
- **Editing:** edit existing text in its original font, edit images, annotations, signatures, forms, and redaction
  that really removes content.
- **i ♡ tools (Ctrl+T):** 32 tools in one dashboard.
  - merge, split, organise, rotate, page numbers
  - compress, repair, PDF/A
  - conversion to and from Word, PowerPoint, Excel and images; HTML to PDF; PDF to Markdown
  - watermark, crop, forms (with field detection), compare
  - unlock, protect, sign, redact
  - Scan to PDF, OCR, AI summaries and translation
- **Workflows:** chain tools into reusable steps, for example *merge → number pages → compress*.
- **Ask Copilot:** optional, uses your own OpenAI key (stored encrypted on your PC). Includes the AI PowerPoint
  generator.
- **Finder for Windows integration,** light and dark themes, and crash recovery.

Everything except the AI tools runs on your PC. Nothing is uploaded unless you start an AI action and confirm it.

### Please note

- This is the first public build.
- The engine is covered by 54 automated tests on real documents, run on Windows and Linux.
- Each build is launch-checked on Windows (the window must open), but the interface hasn't had broad hands-on testing
  yet.
- Known limitations are listed in
  [docs/KNOWN-LIMITATIONS.md](https://github.com/ghall702/PDFStudio/blob/claude/compassionate-wozniak-4qvfk4/docs/KNOWN-LIMITATIONS.md).
  The main ones:
  - certified PDF/A validation needs the free veraPDF
  - Scan to PDF needs a WIA scanner
  - signatures are visual, not certificate-based

Screenshots are attached below.
