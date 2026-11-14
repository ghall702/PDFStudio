<p align="center">
  <img src="docs/readme/hero.png" alt="PDF Studio for Windows" width="100%">
</p>

<p align="center">
  <a href="https://github.com/ghall702/PDFStudio/releases/latest"><img src="https://img.shields.io/github/v/release/ghall702/PDFStudio?style=for-the-badge&label=Download&color=F2545B" alt="Download the latest release"></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/x64%20%26%20ARM64-native-1B2333?style=flat-square" alt="x64 and ARM64">
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 8">
  <img src="https://img.shields.io/badge/engine-PDFium-1AA39A?style=flat-square" alt="PDFium engine">
  <img src="https://img.shields.io/github/downloads/ghall702/PDFStudio/total?style=flat-square&color=F6B93B" alt="Downloads">
</p>

<p align="center">
  <b>A native Windows PDF editor with the feel of PDF Expert.</b><br>
  Built with WPF and Google's PDFium. No Electron, no web view, no account. Your files stay on your PC.
</p>

<br>

## ✨ Highlights

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>⚡ Fast with huge files</h3>
      An 800&nbsp;MB, 683-page photo PDF opens in about 12&nbsp;ms and shows its first page in about 0.1&nbsp;s.
      Smooth scrolling, pinch and Ctrl-wheel zoom at the pointer, tiled rendering and a memory-bounded page cache.
    </td>
    <td width="50%" valign="top">
      <h3>✏️ Real editing</h3>
      Edit existing text in its original font. Move, replace, crop and export images. Annotations, signatures,
      forms, measuring and redaction that really removes the content.
    </td>
  </tr>
  <tr>
    <td valign="top">
      <h3>❤️ i ♡ tools</h3>
      32 tools in one dashboard (<kbd>Ctrl</kbd>+<kbd>T</kbd>): merge, split, compress, convert, watermark, crop,
      protect, sign, OCR and more. Search, favourites, suggestions and drag and drop.
    </td>
    <td valign="top">
      <h3>🔁 Workflows</h3>
      Chain tools into reusable steps, for example <i>merge → number pages → compress</i>, then run them on any set
      of files.
    </td>
  </tr>
  <tr>
    <td valign="top">
      <h3>🔄 Convert anything</h3>
      PDF to and from Word, Excel, PowerPoint and images. HTML to PDF, PDF to Markdown, PDF/A. OCR to searchable
      PDF or Word, with Windows OCR built in.
    </td>
    <td valign="top">
      <h3>🤖 Ask Copilot <sup>optional</sup></h3>
      Chat with your document, summarise, translate and generate PowerPoint decks with your own OpenAI key, stored
      encrypted. Nothing is sent unless you start an AI action.
    </td>
  </tr>
</table>

## 📸 Screenshots

<p align="center">
  <img src="docs/screenshots/02-document.png" alt="Reading a document" width="100%">
  <br><sub>Reading a document, with page thumbnails</sub>
</p>

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/05-i-love-tools.png" alt="i love tools dashboard"><br><sub><b>i ♡ tools</b>: every tool in one place</sub></td>
    <td width="50%"><img src="docs/screenshots/03-page-grid.png" alt="Page grid"><br><sub><b>Page grid</b>: drag to reorder, rotate, extract, split</sub></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/06-tool-compress.png" alt="Compress PDF"><br><sub><b>Compress</b>: presets with size estimates</sub></td>
    <td><img src="docs/screenshots/08-workflow-builder.png" alt="Workflow builder"><br><sub><b>Workflows</b>: chain tools together</sub></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/11-document-dark.png" alt="Dark theme"><br><sub><b>Dark theme</b>: follows Windows</sub></td>
    <td><img src="docs/screenshots/09-settings.png" alt="Settings"><br><sub><b>Settings</b>: 14 categories</sub></td>
  </tr>
</table>

## 📥 Install

1. Open the **[latest release](https://github.com/ghall702/PDFStudio/releases/latest)**.
2. Download the installer for your PC:

   | Your PC | Installer |
   |---|---|
   | Most Windows PCs (Intel or AMD) | `PDFStudio-Setup-<version>-x64.exe` |
   | Windows on ARM (Snapdragon, Surface Pro X) | `PDFStudio-Setup-<version>-arm64.exe` |

3. Run it. It installs for your account only, with no admin prompt, and everything is included, so you don't need
   to install .NET.

> [!NOTE]
> The installer isn't code-signed yet, so Windows SmartScreen may warn. Choose **More info ▸ Run anyway**. To make
> PDF Studio your default PDF app, tick the option at the end of setup and confirm in Windows Settings.

Requires Windows 10 2004 (build 19041) or later. Windows 11 is recommended.

## 🧰 Everything it does

<details>
<summary><b>Viewer</b></summary>

- Continuous, single-page and two-page layouts; pinch and Ctrl-wheel zoom at the pointer
- Tiled rendering, so zoomed pages stay sharp without huge bitmaps
- Page cache bounded by a memory budget; very large files load progressively
- Thumbnails, outline, notes panel, search
</details>

<details>
<summary><b>Editing</b></summary>

- Edit existing text in its original font, falling back per character to a matching installed font
- Move, replace, crop, rotate, export and delete existing images
- Highlights, notes, shapes, ink, stamps and links
- Signatures, form filling and form creation with field detection
- Redaction that removes the underlying text and images, and measuring tools
</details>

<details>
<summary><b>Pages</b></summary>

- Thumbnail grid with drag-to-reorder; drop PDFs or images between pages
- Rotate, duplicate, extract, split, merge, crop and resize pages
- Page numbers and watermarks
</details>

<details>
<summary><b>Conversion and OCR</b></summary>

- PDF to Word, Excel, PowerPoint, text, Markdown and images, plus true extraction of embedded images
- Images, Word, Excel, PowerPoint and HTML to PDF
- OCR to searchable PDF or Word (Windows OCR built in; Tesseract optional), in flowing or preserve-layout mode
- PDF/A conversion
</details>

<details>
<summary><b>Compress, protect and print</b></summary>

- Extreme, Recommended and Low compression presets, with size estimates before you compress
- Password protection, unlocking and repair
- Printing with the manufacturer's driver dialog, n-up, booklet and duplex, in the background
</details>

<details>
<summary><b>Ask Copilot (optional, your own OpenAI key)</b></summary>

- Chat with page references
- Summaries, transcription, translation, study notes and key information
- AI document comparison and generated Word documents
- AI PowerPoint generator: wizard, 12 templates, AI-designed themes, your own `.pptx`/`.potx` templates, editable
  outline, native charts, tables and notes
</details>

<details>
<summary><b>Windows integration</b></summary>

- Installer with file association and a Default apps entry
- Single instance with jump-to-file from Explorer, and crash recovery
- Light and dark themes that follow Windows
- Finder for Windows integration: file picker, reveal and colour tags
</details>

## 🔒 Privacy

Everything except the AI tools runs on your PC. PDF Studio has no account, no telemetry and no cloud storage. AI
actions ask before sending anything, and your API key is stored encrypted with Windows DPAPI. Crash logs stay on
your PC and are scrubbed of anything that looks like a key.

## 🛠️ For developers

```powershell
git clone --recurse-submodules https://github.com/ghall702/PDFStudio.git
cd PDFStudio
dotnet test tests/PdfStudio.Core.Tests
dotnet run --project src/PdfStudio.App
```

You need the .NET 8 SDK. To publish a new release, change [`release/version.txt`](release/version.txt): the
[Release workflow](.github/workflows/release.yml) runs the tests, builds both installers, launches the app on Windows
to check that it opens, captures screenshots and publishes the release.

| Document | What's in it |
|---|---|
| [Building](docs/BUILDING.md) | Build, test, publish, installer |
| [Architecture](docs/ARCHITECTURE.md) | How the engine, renderer and UI fit together; performance design |
| [Benchmarks](docs/BENCHMARKS.md) | Measured performance and memory, and how to reproduce them |
| [Tools](docs/TOOLS.md) | i ♡ tools: every tool, workflows, design and performance |
| [AI](docs/AI.md) | OpenAI integration, model policy, privacy and costs |
| [Presentations](docs/PRESENTATIONS.md) | The presentation generator |
| [Finder](docs/FINDER.md) | Finder for Windows integration |
| [Feature report](docs/FEATURE-REPORT.md) | Feature-by-feature status and how each was verified |
| [Known limitations](docs/KNOWN-LIMITATIONS.md) | What doesn't work yet, or works with caveats |
| [Third-party notices](THIRD-PARTY-NOTICES.md) | Licensing report |

<p align="center"><sub>Screenshots show a fictional sample document, generated by <a href="docs/sample/make_sample.py">docs/sample/make_sample.py</a>.</sub></p>
