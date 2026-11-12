# Known limitations

These are honest notes on what isn't verified, what isn't done, and what works with caveats.

## Not yet verified on Windows

PDF Studio was developed in a Linux container. The engine (`PdfStudio.Core`) was tested and benchmarked there, on
real documents. The WPF app **compiles with no errors but has not been launched or tested on Windows.** Expect
first-run UI bugs: layout issues, wrong bindings, or exceptions in code paths that only run on Windows.

The following are untested:

- **The app itself:** WPF rendering and the real frame times of the viewer. The `--benchmark` mode exists to measure
  these.
- **Windows services:** DPAPI key storage, Windows OCR (`Windows.Media.Ocr`), and the single-instance pipe.
- **Printing:** GDI printing, printer capabilities and the manufacturer's driver dialog.
- **Explorer and Finder integration:**
  - drag and drop with Explorer
  - the installer, file association and Default apps registration
  - the end-to-end round trip with a running Finder for Windows: picker, revealFile, openFolder, filesReceived
  - writing colour tags to NTFS streams
- **Office:** automation through Microsoft Office.
- **Opening generated .pptx and .docx files in Microsoft Office.** They pass Open XML SDK schema validation and open
  correctly in LibreOffice.
- **Live OpenAI calls.** No API key was used in development. The request format, streaming parser, error mapping and
  model filtering are tested against recorded and synthetic responses, but no request has been sent to OpenAI.

CI (`.github/workflows/build.yml`) builds, tests and packages on `windows-latest` and runs the app benchmark there.
That's the first place Windows-specific failures will show up.

## Editing

- **Text editing**
  - **Complex scripts:** Arabic, Hebrew and Indic text is placed without OpenType shaping or bidirectional
    reordering. Editing such text may produce wrong glyph forms or order. Latin, Greek, Cyrillic and CJK text is fine.
  - **Fonts without a Unicode map:** text in Type 3 fonts, or in fonts with no Unicode mapping, can't be read as
    text, so it can't be edited in place. You can redact it and add new text instead.
  - **Re-flow:** edited paragraphs re-flow inside their original box. If the new text is much longer it can extend
    below the box; nothing is pushed down the page, as in PDF Expert.
  - **Restricted fonts:** fonts whose licence forbids embedding are never used for edits. The next fallback font is
    used instead.
- **Image editing** works on images placed directly on the page. Images nested inside form XObjects (common in
  some generators' headers and stamps) are found by **Extract Embedded Images**, but can't be selected for editing.
- **Digital signatures:** editing a signed document invalidates its signatures. PDF Studio warns the first time you start editing one. Creating
  certificate-based digital signatures isn't supported; signatures are visual.

## Conversion and OCR

- **PDF to Word, flowing mode** rebuilds paragraphs, headings, lists and simple tables. Complex layouts (magazines,
  forms, tables with merged cells) are approximated; preserve-layout mode keeps positions but is harder to edit.
- **OCR accuracy** depends on the engine. Windows OCR needs the language pack for the document's language; Tesseract
  needs its `traineddata`.
- **Office to PDF** needs Microsoft Office or LibreOffice installed. Neither is bundled.

## Compression

Compression re-encodes images and rewrites streams. It doesn't:

- subset or deduplicate fonts
- convert JBIG2 or CCITT images
- remove unused objects beyond what PDFium's save does

Files that are mostly text and vector graphics shrink little.

## AI

- **Requires your own OpenAI API key and credit.** Costs shown are estimates.
- **Very long documents** are summarised map-reduce style, in several requests, which costs more and takes longer.
  The plan is shown before you confirm.
- **Image generation** depends on the image models your account can use.

## Presentations

- **SmartArt** and animations aren't generated. Diagrams are drawn with shapes; charts and tables are native.
- **Imported templates** work best with standard placeholders (title, body, picture). Templates without them fall back
  to positioned text boxes on the closest layout.

## Application

- **Keyboard shortcuts** are a fixed set, listed in Settings. They can't be remapped yet.
- **The installer isn't code-signed**, because no certificate was purchased. SmartScreen will warn until it is signed.
- **There's no auto-update.** The optional update check only tells you a newer release exists.
- **Default PDF app:** Windows requires the user to confirm the default in Settings. Apps can't set it silently.
- **Crash recovery** snapshots skip documents over 300 MB, because copying them every two minutes would cost more
  than it protects. Undo still works for those documents.

## i ♡ tools

- **Not verified on Windows yet.** The dashboard, the tool windows, the workflow builder and Scan to PDF are compiled
  but haven't been run. CI's `--selftest` covers:
  - the registry and the search examples
  - dashboard layout at several widths and scaling factors
  - opening every tool window and the workflow builder

  That needs an interactive desktop on the runner.
- **PDF/A:**
  - **No certified validation here.** veraPDF couldn't be run in the development environment, so results were checked
    only by PDF Studio's own rules. Those cover the requirements the converter fixes and common failure causes, not
    the full ISO rule set. Without veraPDF installed, PDF Studio never calls a file compliant.
  - **Not fixed automatically:**
    - device CMYK colour (needs a CMYK output intent, and none is bundled)
    - transparency for PDF/A-1
    - non-embedded CID (CJK) fonts with no installed substitute
    - non-embedded Symbol/ZapfDingbats where no matching font is installed
  - **Annotations without a stored appearance** are removed, and reported, because PDF/A requires one.
- **Repair:** works on what PDFium can parse and what's left in the bytes. Heavily encrypted or compressed object
  streams that are damaged can't be salvaged beyond their readable parts. Salvaged text from custom-encoded fonts may
  be unreadable and is dropped.
- **HTML to PDF:**
  - Needs Microsoft Edge (part of Windows) or Chrome.
  - Pages that require a login or block automation won't render.
  - The browser runs headless with a temporary profile and a loopback-only debugging port for the duration of one
    conversion.
- **Excel to PDF:** selecting worksheets, orientation and fit to width need Microsoft Excel. LibreOffice converts the
  whole workbook using its own page setup, and the result says so.
- **Forms:**
  - Detection covers underscore lines, empty boxes and check squares. Unusual layouts need manual placement.
  - Created fields use Helvetica and ZapfDingbats (standard PDF fonts), so non-Latin field values may not display
    until the viewer regenerates the appearance.
- **Scan to PDF:**
  - Untested: no scanner was available. It uses WIA. TWAIN-only scanners, which have no WIA driver, aren't supported.
  - Phone import works through WIA camera devices, Phone Link, OneDrive, USB or dropped photos. There's no direct
    phone-scanning app, which would need a companion app.
- **Sign:**
  - Signatures are visual. Certificate-based digital signatures aren't implemented.
  - Requesting signatures from other people isn't supported, because it would need a third-party service.
- **Crop:** sets the visible crop box. Content outside it stays in the file; use Redact to remove it.
