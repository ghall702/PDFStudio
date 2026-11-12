# i ♡ tools

i ♡ tools is PDF Studio's single destination for PDF processing. It's modelled on the layout of iLovePDF's tools
directory (category pills, tool cards, "Create a workflow") but uses PDF Studio's own design system and original icons.

## Opening it

- The **i ♡ tools** button in the document toolbar, next to the editing modes.
- On Home: the **i ♡ tools** sidebar item, the header button, or the banner on the Tools page.
- **Ctrl+T** from anywhere.

It opens as a tab. The document you were viewing becomes the default input for every tool.

## The dashboard

- **Search:** matches titles, keywords and descriptions, with synonyms. For example:
  - "compress" puts Compress PDF first;
  - "word" finds PDF to Word and Word to PDF;
  - "images" finds PDF to JPG, JPG to PDF, Edit PDF, Redact and Scan.

  Press Enter to launch the top result.
- **Category filters:** All Tools, Workflows, Organise, Optimise, Convert, Edit, Security, Intelligence.
- **Suggested for this document:** lightweight local checks on the first four pages, at background priority.
  - Scanned pages suggest OCR.
  - Image-heavy files suggest Compress.
  - Selected pages suggest Split/Extract; a selected image suggests exporting it.
  - Form fields suggest Forms; encryption suggests Unlock; long documents suggest Split.
- **Favourites:** the ☆ on a card, or its right-click menu.
- **Recently used:** the last eight tools launched.
- **Drag and drop:** drop files from Finder or Explorer onto a card. For example, five PDFs dropped on Merge PDF open
  Merge with those five files loaded. Files dropped on a workflow card open the workflow with those files ready to run.
- **Layout and themes:** responsive cards (one column on narrow windows, up to four on wide ones), pixel-smooth
  scrolling, and light and dark themes. Every element is keyboard-reachable (Tab, Enter or Space on a card).

## Tools

**Engine** says what does the work.

- **Existing:** a service that already existed in PDF Studio.
- **New:** added for this suite.
- **Interactive:** opens the editing mode of the open document.

### Organise PDF

| Tool | Engine | Notes |
|---|---|---|
| Merge PDF | Existing merge, extended | Drag to reorder, first-page previews, a per-file page range, protected files (password asked once) |
| Split PDF | Existing split, extended | By ranges, extract pages into one file, every page, groups of N; files or ZIP |
| Organise PDF | Interactive: page grid | Reorder, insert, delete, duplicate, rotate, extract, drop PDFs between pages, undo/redo |
| Rotate PDF | Existing | 90°, 180°, 270°; all, a range or the last page; many PDFs at once; preview |
| Page Numbers | Existing, extended | Position, font, colour, size, start number, 1/i/I/a/A styles, excluded pages, “Page n of N”; preview |

### Optimise PDF

| Tool | Engine | Notes |
|---|---|---|
| Compress PDF | Existing | Extreme, Recommended, Low and Advanced custom (dpi, JPEG quality, greyscale, metadata). Shows the original size, an estimate before running, and the actual size after. Batch. Local only |
| Repair PDF | New | Analyses the header, end marker, startxref and xref; rebuilds the xref; strips junk before the header; recovers page by page; salvages text and JPEGs when no structure survives. Writes a report and never overwrites the original |
| PDF to PDF/A | New | PDF/A-1b, 2b, 2u, 3b. Fixes fonts (embedding metric-compatible installed fonts), colour (sRGB output intent), XMP metadata, actions, annotations, LZW, transfer functions and attachments. Then validates: PDF Studio's rule checks, plus veraPDF when installed. Without veraPDF a file is **not** called compliant |

### Convert PDF

| Tool | Engine | Notes |
|---|---|---|
| PDF to Word | Existing | Editable Document or Preserve Layout; OCR for scans; images and tables |
| PDF to PowerPoint | Existing, plus a new fallback | Editable slides (text boxes and images), or exact page pictures for complex pages. Separate from the AI presentation generator |
| PDF to Excel | Existing | Tables become worksheets; OCR for scanned tables |
| Word to PDF | Existing, extended | Microsoft Office (exact layout) or LibreOffice |
| PowerPoint to PDF | Existing, extended | All slides or selected slides (any engine: convert, then keep exactly those pages) |
| Excel to PDF | Existing, extended | Whole workbook or chosen sheets, orientation, fit to width, ignore print areas (Office). LibreOffice converts the whole workbook and says so |
| PDF to JPG | Existing | Two modes: render pages (PNG/JPEG/TIFF/WebP, dpi, quality), or extract the embedded images at original quality. ZIP |
| JPG to PDF | Existing, extended | Order, page size, orientation, margins, fit or fill; JPEGs embedded without recompression |
| HTML to PDF | New | Local file or URL. Paper, margins, orientation, background, scale. Uses the installed Microsoft Edge (headless, DevTools protocol), started only for the conversion with a throwaway profile. No browser is bundled |
| PDF to Markdown | New | Headings, paragraphs, lists, tables (ruled and aligned), hyperlinks (link annotations and bare URLs), optional image export, OCR for scans |

### Edit PDF

| Tool | Engine | Notes |
|---|---|---|
| Edit PDF | Interactive: Edit/Annotate | Existing text and image editing, add text/images/shapes/drawings/links, font matching |
| Watermark | Existing, extended | Text or image, opacity, position (7 places), rotation, font, colour, behind or above content, page selection; preview |
| Crop PDF | New | Drag the area to keep, or type exact margins (mm). Applies to this page, selected pages, all pages or a range. Undoable |
| PDF Forms | Interactive: Forms, plus new creation | Fill existing fields; **Detect fields** (underscore lines, boxes, check squares); add text fields, check boxes, radio groups and drop-downs by dragging; saves a fillable copy with stored appearances |
| Compare PDF | Existing, extended | Side by side, synchronised scrolling, word and visual differences, **comparison report** (.docx, .md, .txt) |

### PDF Security

| Tool | Engine | Notes |
|---|---|---|
| Unlock PDF | New | Needs the document's password; never guesses or bypasses one |
| Protect PDF | Existing | AES-256, open and permissions passwords, permissions; writes a new file (the original stays unprotected) |
| Sign PDF | Interactive: Sign | Draw, type or import a signature. Saved signatures are DPAPI-encrypted for your Windows account. Place and resize |
| Redact PDF | Interactive: Redact | Text, areas and images, verified by re-extraction. **Saving offers a separate redacted copy by default** |

### PDF Intelligence

| Tool | Engine | Notes |
|---|---|---|
| Scan to PDF | New | WIA scanners (flatbed, document feeder, duplex), colour/greyscale/black-and-white, 150–600 dpi, the manufacturer's dialog, phone and camera import over WIA, photo files; rotate, crop, reorder, delete; optional OCR |
| OCR PDF | Existing | Searchable PDF, Word (both modes) or text; language; deskew; only pages without text |
| AI Summarizer | Existing (Ask Copilot) | Brief, detailed, executive, key points, page by page, section by section, custom; uses your OpenAI key |
| Translate PDF | Existing | Auto-detect or a chosen source language; whole document or selected pages; Word or PDF; **side-by-side review** of the original and the translation |

## The shared tool window

File-based tools share one window:

- **Header:** the tool's name, description and an Offline or AI badge.
- **Files:** the open document is used automatically. You can also click, drop or drag to reorder; each file shows a
  first-page thumbnail; you're asked for the password of a protected file once.
- **Options and preview:** a live preview of page 1 for page numbers, watermarks and rotation; live estimates for
  compression.
- **Output:** the folder chooser defaults to the input's folder. Originals are never overwritten; new names get
  “(2)”.
- **Running:** **Process**, with progress and **Cancel**. Each job is a background task, so it also appears in the
  tasks list.
- **Results:** **Open**, **Show in Finder/Explorer** and **Save as…**, plus a report where useful (sizes, repair
  findings, PDF/A verdict).

Dialogs use Finder for Windows when the integration is on, and the standard Windows dialogs otherwise.

## Workflows

Open them from the **Create a workflow** card, the Workflows filter, or right-click a tool ▸ *Start a workflow with
this tool*.

- **Builder:** add steps (grouped by category), reorder, enable or skip, configure each step, delete. Rename,
  duplicate and delete workflows. Templates are read-only; duplicate one to customise it.
- **Steps (24):**
  - Merge, remove pages (“last” supported), extract pages, rotate, split, page numbers
  - Compress, repair, PDF/A, flatten
  - Images to PDF, Office to PDF; to Word, Excel, PowerPoint, Markdown, text or images
  - Watermark, protect, unlock, remove metadata
  - OCR
  - Save (folder, name pattern, optional ZIP)
- **Templates:** Prepare PDF for email; Convert scanned documents to Word; Scans to searchable PDF; Archive as
  PDF/A; Share confidentially; PDFs to Markdown notes.
- **Running:**
  - Drop files, and you're asked once for any protected file's password.
  - Shows live progress for each step, with cancel.
  - Reports each step's status, duration and any error.
  - Results come with Open and Show links.
- **Safety:**
  - Inputs are never modified. Every step writes new files in a private work folder.
  - Results are moved to the destination only if every step succeeded. A failure or cancellation writes nothing and
    deletes the work folder.
  - Existing files are never overwritten.
  - Steps pass files they don't apply to straight through. For example, Images to PDF ignores PDFs.
- **Engine:** `PdfStudio.Core/Workflows`. Each step is a thin adapter over the same service the matching tool uses,
  and is covered by automated tests on real files: order, batch, failure, cancellation, OCR and storage.

## Performance and footprint

- **Nothing new at start-up.** The dashboard is created the first time it's opened. The registry is a list of plain
  records.
- **Engines load on demand:**
  - OCR, Office automation, the HTML browser, PDF/A (PDFsharp) and veraPDF, WIA scanning and AI are each loaded or
    started only when a tool needs them.
  - The browser and WIA are external processes or COM objects, released when the job ends.
- **Same engine:** one copy of PDFium and the same render scheduler and priority gate. Tool work runs as background
  tasks at Background priority with bounded concurrency, so viewing and scrolling always win.
  - Re-measured after this expansion, scrolling the 800 MB file showed 0.19% blank page frames, both idle and while
    212 background 300-dpi renders ran. While re-measuring, a slow-storage opening problem was found and fixed: the
    first page is now sharp in 0.41 s instead of 5.8 s at hard-disk latency. See [BENCHMARKS.md](BENCHMARKS.md).
- **Small previews:**
  - File thumbnails render one at a time at 96 px.
  - Tool previews render page 1 only, at about 560 px, and are debounced while you type.
  - No full-resolution previews are generated.
- **No servers:** no browser-based UI and no always-running server. Phone scanning works through normal Windows
  mechanisms (WIA camera import, Phone Link, OneDrive, USB, or dropping photos). A direct phone-to-PC scanning app would
  need a companion app and is not included.
