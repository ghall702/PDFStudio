# PDF Studio for Windows

A native Windows 11 PDF editor modelled on the look and feel of PDF Expert for macOS. Built with WPF on .NET 8 (C#,
MVVM) and Google's PDFium engine. No Electron, no web view.

- **Viewer:** smooth continuous scrolling, pinch/Ctrl-wheel zoom at the pointer, and tiled rendering. The page cache
  is bounded by a memory budget. Built for very large files: an 800 MB, 683-page photo PDF opens in about 12 ms
  (see [docs/BENCHMARKS.md](docs/BENCHMARKS.md)).
- **Editing:** edit existing text in its original font, falling back per character to a matching installed font.
  Move, replace, crop, rotate, export and delete existing images. Also annotations, signatures, forms, redaction
  that really removes content, and measuring.
- **Pages:** a thumbnail grid with drag-to-reorder. Drop PDFs or images between pages. Rotate, duplicate,
  extract, split, merge, crop, resize, page numbers and watermarks.
- **Conversion:**
  - OCR (Windows OCR built in; Tesseract optional) to searchable PDF or to Word, in flowing or preserve-layout mode.
  - PDF to Word, Excel, PowerPoint, text and images.
  - True extraction of embedded images.
  - Images, Word, Excel and PowerPoint to PDF.
- **Compression:** Extreme, Recommended and Low presets, with size estimates before you compress.
- **Printing:** the manufacturer's driver dialog, n-up, booklet and duplex. Printing runs in the background.
- **Ask Copilot (OpenAI, your own key):**
  - chat with page references
  - summaries, transcription, translation, study notes and key information
  - AI document comparison
  - generated Word documents
  - the **AI PowerPoint generator**: wizard, 12 templates, AI-designed themes, your own .pptx/.potx templates,
    editable outline, native editable charts, tables and notes, and validation before export.
- **Windows integration:**
  - installer, file association and the Default apps entry
  - single instance, jump-to-file from Explorer, crash recovery
  - light and dark themes that follow Windows
  - Finder for Windows integration: file picker, reveal, colour tags
  - a 14-category Settings window.
- **i ♡ tools:** every PDF tool in one dashboard (Ctrl+T), with search, filters, favourites, suggestions and drag
  and drop.
  - Merge, split, organise, rotate, page numbers, compress, repair, PDF/A
  - Office and image conversions, HTML to PDF, PDF to Markdown
  - Watermark, crop, forms (with field detection), compare, unlock, protect, sign, redact
  - Scan to PDF, OCR, AI summaries and translation
  - **Reusable workflows** that chain these tools together.

## Screenshots

Captured automatically from the released app on Windows by the [Release workflow](.github/workflows/release.yml).

| | |
|---|---|
| ![Document view](docs/screenshots/02-document.png) | ![i ♡ tools](docs/screenshots/05-i-love-tools.png) |
| Document view with page thumbnails | i ♡ tools dashboard |
| ![Page grid](docs/screenshots/03-page-grid.png) | ![Compress tool](docs/screenshots/06-tool-compress.png) |
| Page grid | Compress, with size estimates |
| ![Workflow builder](docs/screenshots/08-workflow-builder.png) | ![Dark theme](docs/screenshots/11-document-dark.png) |
| Workflow builder | Dark theme |

More in [docs/screenshots](docs/screenshots).

## Install

1. Go to **[Releases](https://github.com/ghall702/PDFStudio/releases/latest)**.
2. Download the installer for your PC:
   - `PDFStudio-Setup-<version>-x64.exe` for most PCs
   - `PDFStudio-Setup-<version>-arm64.exe` for Windows on ARM
3. Run it. It installs per user, with no admin prompt, and you don't need to install .NET.

The installer isn't code-signed yet, so SmartScreen may warn: choose **More info ▸ Run anyway**. To make PDF Studio
your default PDF app, tick the option at the end of setup and confirm in Windows Settings.

The installer is built from [`installer/PDFStudio.iss`](installer/PDFStudio.iss) by the
[Release workflow](.github/workflows/release.yml). To publish a new version, change
[`release/version.txt`](release/version.txt).

## Documentation

| | |
|---|---|
| [docs/BUILDING.md](docs/BUILDING.md) | Build, test, publish, installer |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | How the engine, renderer and UI fit together; performance design |
| [docs/BENCHMARKS.md](docs/BENCHMARKS.md) | Measured performance and memory, and how to reproduce |
| [docs/TOOLS.md](docs/TOOLS.md) | i ♡ tools: every tool, workflows, design and performance |
| [docs/AI.md](docs/AI.md) | OpenAI integration, model policy, privacy, costs |
| [docs/PRESENTATIONS.md](docs/PRESENTATIONS.md) | The presentation generator |
| [docs/FINDER.md](docs/FINDER.md) | Finder for Windows integration |
| [docs/FEATURE-REPORT.md](docs/FEATURE-REPORT.md) | Feature-by-feature completion status and how each was verified |
| [docs/KNOWN-LIMITATIONS.md](docs/KNOWN-LIMITATIONS.md) | What doesn't work yet or works with caveats |
| [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) | Licensing report |

## Quick start (developers)

```powershell
git clone --recurse-submodules https://github.com/ghall702/PDFStudio.git
cd PDFStudio
dotnet test tests/PdfStudio.Core.Tests
dotnet run --project src/PdfStudio.App
```

Requires Windows 10 2004 (build 19041) or later; Windows 11 recommended. The .NET 8 SDK is needed to build. The
installer is self-contained, so users don't need .NET installed.
