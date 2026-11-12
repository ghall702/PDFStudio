# Feature completion report

**How to read this.** Each feature is marked by the strongest evidence that exists for it:

- **Tested:** covered by an automated proof test on real documents (`tests/PdfStudio.Core.Tests`, 53 tests, all
  passing). Outputs are checked by re-opening them, re-extracting text and pixels, and validating schemas.
- **Measured:** covered by the benchmark harness; see [BENCHMARKS.md](BENCHMARKS.md).
- **Built:** implemented in the WPF app, compiling with no errors, and wired to the tested engine code, but **not yet
  run on Windows**. The development environment was a Linux container, where WPF can be compiled but not shown. CI
  builds, tests and packages on `windows-latest`.

## Viewer

| Feature | Status |
|---|---|
| Continuous, single, two-page and cover views; fit width, fit page and actual size | Tested (layout) · Built (UI) |
| Smooth scrolling; touchpad and precision wheel; eased mouse-wheel notches; horizontal wheel | Built |
| Pinch and Ctrl-wheel zoom anchored at the pointer; tiled high-zoom rendering | Tested (planner) · Built |
| Lazy rendering, bounded adaptive caches, prefetch, cancellation of stale renders | Tested · Measured |
| Scrolling takes priority over OCR, compression, AI and thumbnails (priority gate) | Measured |
| 800 MB / 683-page PDF: 12.7 ms open, 106 ms to first page, flat memory with recycling | Measured |
| Progressive page sizes for huge files on slow storage (first page sharp in 0.41 s instead of 5.8 s at 8 ms/read) | Tested · Measured |
| Outline (bookmarks) and page labels; links; search with highlights | Tested (engine) · Built |
| Tabs, recents with thumbnails, session restore, dark and light themes following Windows | Built |

## Pages

| Feature | Status |
|---|---|
| Thumbnail grid with multi-select and drag-to-reorder | Built |
| Drop PDFs or images between pages; copy and paste pages between documents | Tested (insert) · Built |
| Rotate, delete, duplicate, reverse, extract, insert blank, crop, resize, with undo and redo | Tested |
| Merge and split (by range, every N pages, by size) | Tested |
| Page numbers and watermarks as real text | Tested |

## Editing

| Feature | Status |
|---|---|
| Edit existing text in its original font; per-character fallback to a matching installed font; survives save and reopen | Tested (Word-made and ReportLab PDFs) |
| Move, delete and add text blocks; style inspector | Tested (engine) · Built (UI) |
| Replace (keeping the JPEG bytes and frame), crop, rotate, move, resize, delete, insert and export existing images | Tested |
| Highlight, underline, strikethrough, ink, notes, free text, shapes, stamps, links | Tested |
| Signatures (draw, type, image) and stamps | Built |
| Form filling (text, check boxes, radio buttons, lists) | Tested (engine) · Built |
| Redaction that removes text and image pixels | Tested |
| Measure (distance with a configurable scale) | Built |
| Redline | Tested (annotation) · Built |
| Undo and redo for all of the above | Tested |

## Conversion and OCR

| Feature | Status |
|---|---|
| OCR to a searchable PDF (invisible text layer, deskew, one undo step) | Tested (Tesseract) · Built (Windows OCR) |
| OCR to Word, flowing mode and preserve-layout mode | Tested |
| PDF to Word, Excel, PowerPoint and text (schema-valid) | Tested |
| PDF to images: PNG, JPEG, TIFF, WebP, ZIP | Tested |
| True extraction of embedded images (original bytes, de-duplicated) | Tested |
| Images to PDF | Tested |
| Word, Excel and PowerPoint to PDF (Office automation, or LibreOffice) | Built (needs Office or LibreOffice installed) |
| Compare PDFs (word diff and visual diff, synchronised views) | Tested (engine) · Built |

## Compression, security and printing

| Feature | Status |
|---|---|
| Extreme, Recommended and Low presets with estimates; never makes a file larger; text and vector content preserved | Tested (−83% / −78%, estimates within 2%) |
| Password (AES-256), metadata editing and stripping | Tested |
| Print dialog: printers, the manufacturer's driver dialog, copies, ranges, n-up, booklet, duplex, scaling, grayscale; preview | Tested (planner) · Built (GDI path) |
| Background printing with progress and cancel | Built |

## AI

| Feature | Status |
|---|---|
| Your own key, DPAPI-encrypted; never logged | Built (DPAPI); Tested (privacy flags in requests) |
| Current models only; legacy and non-chat models filtered; updatable policy | Tested |
| Ask Copilot with retrieval, page references, streaming, scopes, map-reduce for long documents | Tested (retrieval, streaming parser, error mapping) · Built |
| Summaries, key information, study notes, translation, transcription, AI compare, Word generation | Built |
| Cost estimates before upload; usage ledger | Built |

## Presentation generator

| Feature | Status |
|---|---|
| Wizard: purpose, audience, length, design, images, outline, slides, export | Built |
| 12 templates, AI-generated designs, colour and font editing, design adjustments | Tested (compose, render, validate) · Built |
| Import your own .pptx or .potx template | Tested |
| Native editable charts, tables, speaker notes; images | Tested (schema-valid) |
| Validation: overflow, clipping, contrast, sizes, aspect ratio, notes, fonts, package | Tested |

## Windows and Finder integration

| Feature | Status |
|---|---|
| Installer (per user or all users), file association, Default apps entry, App Paths | Built (Inno Setup script; CI compiles it) |
| Set as default PDF app (opens the Windows Settings page, where the user confirms) | Built |
| Single instance with file forwarding | Built |
| Crash recovery snapshots; crash logs with key redaction; atomic saves | Tested (atomic save) · Built |
| Finder: file picker with native fallback, revealFile, openFolder, filesReceived, colour tags, toggle | Built (against the real library) |
| Settings: 14 categories, responsive, scrollable, fits the monitor | Built |
| Background task manager (progress, cancel, outputs) | Built |
| Keyboard shortcuts | Built (fixed set; see limitations) |
| Update check (GitHub releases, once a day, optional) | Built |

## i ♡ tools (see [TOOLS.md](TOOLS.md))

| Feature | Status |
|---|---|
| i ♡ tools button (document toolbar, Home, Ctrl+T) and dashboard tab | Built (self-test in CI) |
| Central tool registry: 32 tools, stable ids, categories, keywords, capabilities, entry points | Built (self-test: unique ids, every non-interactive tool has a window, every workflow step exists) |
| Search with synonyms (“compress”, “word”, “images”), category filters, favourites, recents | Built (self-test checks the three example searches) |
| Contextual suggestions from lightweight inspection of the open document | Built |
| Drag files onto a tool card or workflow card | Built |
| Responsive cards, light and dark themes, keyboard access | Built (self-test checks nothing is cut off at 640/800/1024/1600 px and at 125%/150% scaling) |
| Shared tool window: files, thumbnails, passwords, reorder, options, preview, estimates, progress, cancel, results | Built |
| Merge with per-file page ranges | Tested |
| Split: ranges, extract to one file, every page, groups; ZIP | Tested |
| Rotate (batch), Page Numbers (styles, exclusions, position, font, colour) with preview | Tested (engine) · Built (UI) |
| Compress: three presets plus custom, estimate/actual sizes, batch | Tested (engine) · Built (UI) |
| Repair: analysis, xref rebuild, junk/EOF fixes, per-page recovery, salvage, report; never overwrites | Tested (truncated, prefixed, broken xref, 60% truncated, structure destroyed) |
| PDF/A-1b/2b/2u/3b conversion with validation; not called compliant without veraPDF | Tested (internal rule checks on a Word export and a ReportLab file with non-embedded fonts, text and appearance preserved); veraPDF not run here |
| PDF to Word / Excel / PowerPoint (editable or exact pictures) | Tested (Word/Excel/PowerPoint schema-valid and editable) · Built (exact pictures) |
| Layout analysis uses vector bullets and ruled tables | Tested (Chromium-made PDF: lists and table recovered) |
| Word / PowerPoint (selected slides) / Excel (sheets, orientation, fit) to PDF | Tested (selected slides via LibreOffice) · Built (Excel options need Microsoft Excel) |
| PDF to JPG: pages and embedded images | Tested |
| JPG to PDF: order, paper, orientation, margins, fit or fill | Tested (engine) · Built (fill option) |
| HTML to PDF via the installed browser, paper/margins/orientation | Tested (Chromium on Linux; Edge on Windows in CI) |
| PDF to Markdown: headings, lists, tables, links, images, OCR | Tested |
| Watermark: text/image, position, font, colour, opacity, rotation, pages, preview | Tested (position and font) · Built (UI) |
| Crop PDF: visual region or margins; page scope; undo | Built |
| PDF Forms: detect fields, add text/check box/radio/drop-down, fill, save fillable copy | Tested (detection on a ReportLab flat form; created fields filled through PDFium and saved) · Built (placement UI) |
| Compare: side by side plus a report (.docx/.md/.txt) | Tested (report is a valid, editable Word document) |
| Unlock (password required, no bypass) / Protect | Tested |
| Sign: DPAPI-encrypted saved signatures, delete | Built |
| Redact: separate redacted copy by default | Built (redaction itself Tested) |
| Scan to PDF: WIA flatbed/feeder/duplex, colour, dpi, manufacturer dialog, camera import, review, OCR | Built (no scanner available here) |
| OCR PDF: searchable PDF, Word, text; batch | Tested (engine) · Built (UI) |
| AI Summarizer, Translate with side-by-side review | Built (existing AI features) |
| Workflow engine: 24 steps, 6 templates, save/rename/duplicate/delete, batch, per-step progress, cancel, errors | Tested (order, batch, failure leaves nothing behind, cancellation, OCR, storage) |
| Visual workflow builder and runner | Built |
