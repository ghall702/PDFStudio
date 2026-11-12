# Third-party notices and licensing report

PDF Studio for Windows is built on the components below. Everything that ships inside the installer is under a
permissive licence (MIT, BSD, Apache-2.0, zlib-style, or similar) that allows closed- or open-source redistribution with
attribution. **Nothing GPL, AGPL or LGPL is linked into or shipped with the app.** Optional external tools (Tesseract,
LibreOffice, Microsoft Office) are *not* bundled; the app only runs them if the user has installed them.

## Shipped with the app

| Component | Version | Licence | Used for |
|---|---|---|---|
| .NET 8 runtime and WPF (self-contained publish) | 8.0 | MIT | Runtime and UI framework |
| PDFium (via `bblanchon.PDFium.Win32`) | 158.0.8125 (chromium/7xxx) | BSD-3-Clause (PDFium); MIT (packaging) | Rendering, text, editing, forms, annotations, printing |
| PDFium's bundled libraries: FreeType, libjpeg-turbo, libpng, zlib, OpenJPEG, Little-CMS, libtiff, Abseil, ICU data | as bundled | FreeType Licence (FTL, BSD-style option), IJG/BSD-3, libpng, zlib, BSD-2, MIT, libtiff (BSD-style), Apache-2.0, Unicode | Fonts, images, colour management inside PDFium |
| SkiaSharp (+ `SkiaSharp.NativeAssets.Win32`) | 3.119.1 | MIT (SkiaSharp); BSD-3-Clause (Skia) | Image processing, slide previews, glyph coverage checks |
| DocumentFormat.OpenXml (Open XML SDK) | 3.3.0 | MIT | Word, Excel and PowerPoint output; package validation |
| PDFsharp | 6.2.1 | MIT | AES-256 encryption, metadata, image-stream replacement during compression |
| System.IO.Hashing | 8.0.0 | MIT | xxHash for image de-duplication |
| System.Security.Cryptography.ProtectedData | 8.0.0 | MIT | Windows DPAPI for the OpenAI API key |
| FinderForWindows.Integration (vendored, `external/`) | Finder commit `faf8c539` | Same owner as PDF Studio; no third-party licence | Finder file picker, reveal, open-folder, colour tags |
| DownloadDock.Integration (git submodule, `external/DownloadDock`) | commit `96b3f71` | Same owner as PDF Studio; public repository | Shared protocol used by FinderForWindows.Integration |

FreeType is dual-licensed (FTL or GPLv2); PDF Studio uses it under the **FreeType Licence**, which requires the credit:
*Portions of this software are copyright © The FreeType Project (www.freetype.org). All rights reserved.*

## Used only if the user installs them (not bundled)

| Tool | Licence | Behaviour if missing |
|---|---|---|
| Windows.Media.Ocr (part of Windows) | Windows licence | Built-in default OCR engine |
| Tesseract OCR (`tesseract.exe`) | Apache-2.0 | Optional higher-accuracy OCR engine, selectable in Settings ▸ OCR |
| LibreOffice (`soffice`) | MPL-2.0 | Optional Word/Excel/PowerPoint → PDF conversion |
| Microsoft Office | Microsoft licence | Preferred Office → PDF conversion through automation when installed |
| OpenAI API | OpenAI terms; the user's own key | All AI features; nothing is sent without the user starting an action |

## Build and test only (not shipped)

| Component | Licence |
|---|---|
| xUnit, Microsoft.NET.Test.Sdk | Apache-2.0 / MIT |
| `bblanchon.PDFium.Linux`, `SkiaSharp.NativeAssets.Linux.NoDependencies` | as above (Linux test runs) |
| Inno Setup | Inno Setup licence (free, permits commercial installers) |
| `tests/assets/template_forestbird.pptx` | Derived from LibreOffice's bundled “Forestbird” Impress template (MPL-2.0); test fixture only |
| Other test fixtures (`tests/assets`) | Generated for this project by `tests/assets/source/make_fixtures.py` |

## Fonts and icons

No fonts are redistributed. The UI uses Segoe UI Variable and Segoe Fluent Icons, which are part of Windows. When
editing PDF text, PDF Studio embeds subsets of fonts *installed on the user's PC* into the user's own documents, which
is the normal embedding permission granted by those fonts' `fsType` flags; fonts flagged “restricted licence
embedding” are skipped in favour of the next fallback.

The app icon and document icon in `src/PdfStudio.App/Assets` were drawn for this project.

## Licence texts

- MIT: <https://opensource.org/license/mit>
- BSD-3-Clause: <https://opensource.org/license/bsd-3-clause>
- Apache-2.0: <https://www.apache.org/licenses/LICENSE-2.0>
- PDFium: <https://pdfium.googlesource.com/pdfium/+/main/LICENSE>
- FreeType Licence: <https://freetype.org/license.html>
- MPL-2.0: <https://www.mozilla.org/MPL/2.0/>
