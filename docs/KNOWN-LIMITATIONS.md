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
