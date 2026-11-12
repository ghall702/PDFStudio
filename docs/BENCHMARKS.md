# Benchmarks

Performance and memory are tracked as requirements. This page reports **what was actually measured**, on what, and
what has **not** been measured yet.

## What was measured, and where

All numbers below come from `tools/PdfStudio.Bench`. It runs the same engine code the app uses (PDFium bindings, the
priority gate, the render scheduler, the viewport planner, the byte-budgeted cache and recycling), headless, in the
Linux build container used to develop PDF Studio.

- **Machine:** 4 vCPUs, 10 GB memory limit, no GPU.
- **Viewport:** a 1920×1080 laptop at 125% (1536×864 DIPs).
- **Simulated scrolling:** paced at 60 frames per second, at 3,000 DIPs per second, which is brisk wheel scrolling
  of 2–3 pages a second at fit width.
- **Clean run:** the final numbers were recorded with nothing else running. An earlier run that overlapped a
  `dotnet publish` showed a 60-second open. Re-measured with the file cache dropped, a cold open takes 52–112 ms,
  so that figure was contention, not the engine.

**Not measured yet: the WPF app on Windows.** That means startup time, idle memory, real compositor frame times and
input latency. Run `PDFStudio.exe --benchmark <file.pdf>` (see [BUILDING.md](BUILDING.md)); CI runs it on
`windows-latest` and uploads `app-benchmark.json`. It reports:

- startup to first paint, and idle memory on Home and with a document open
- open to a sharp first page
- real frame times (median, p95, p99, max, frames over 33 ms)
- the percentage of frames where every visible page was sharp, where a stand-in was shown, or where a page was blank
- input-priority dispatcher latency while scrolling
- jump-to-page time until sharp
- peak working set

## Test documents

| File | Pages | Size | Content |
|---|---|---|---|
| `photos800.pdf` | 683 | 800.5 MB | One 3000×2000 JPEG photograph per page (generated: `gen-photos out.pdf 800`) |
| `text1000.pdf` | 1,000 | 1.7 MB | Dense text pages with headings (generated: `gen-text out.pdf 1000`) |

## Results (final clean run)

### Opening

| | 800 MB photos | 1,000-page text |
|---|---|---|
| Open | **12.7 ms** | 48 ms |
| Memory added by opening | 8.1 MB | 9.1 MB |
| Open to first visible page rendered | **106 ms** | 122 ms |
| Cold open (file cache dropped), 800 MB | 52–112 ms (two runs) | — |

Opening reads only the cross-reference table through random access. The file is never read into memory.

### Scrolling (20 s at 3,000 DIP/s, 60 fps pacing)

“Blank” means a page frame where a visible page had neither its exact bitmap nor a scaled stand-in. Each frame shows
about two pages.

| | 800 MB photos | 1,000-page text |
|---|---|---|
| Page frames with the exact bitmap | 2,152 / 2,161 | 1,674 / 1,677 |
| Page frames blank | **0.42%** (9) | **0.18%** (3) |
| Time from a page appearing to being sharp, p95 | 0.7 ms | 0.6 ms |
| Visible render (one page, on demand) | 44 ms | 40 ms |
| Prefetch render, median / p95 | 74 / 100 ms | 28 / 37 ms |
| Viewport planning per frame, p99 | 0.10 ms | 0.10 ms |
| Page cache in use / budget | 400 / 410 MB | 389 / 410 MB |
| Peak working set (whole run) | 663 MB | 457 MB |

Prefetch keeps ahead of the scroll: 95% of pages were sharp within 0.7 ms of coming into view.

### Scrolling while background work runs (priority test)

The same scroll was repeated while a background thread rendered pages at 300 dpi continuously, as OCR, export or
compression do, through the Background gate priority.

| | 800 MB photos | 1,000-page text |
|---|---|---|
| 300-dpi background renders during the scroll | 217 | 493 |
| Page frames blank | **0.32%** | **0.12%** |
| Prefetch render, median / p95 | 107 / 152 ms | 44 / 72 ms |

The background work ran at full speed while the scroll was no worse. Prefetch slowed, but stayed ahead of the
viewport. This is the measured evidence for “scrolling takes priority over OCR, compression, AI and thumbnails”.

### Memory when visiting every page of the 800 MB file

Each of the 683 pages was rendered as a thumbnail. PDFium keeps parsed data per document, so its memory grows with
every page visited unless the document is recycled.

| After N pages | Without recycling | **With recycling (shipping behaviour)** |
|---|---|---|
| 100 | +245 MB | +245 MB |
| 200 | +368 MB | +214 MB |
| 300 | +491 MB | +224 MB |
| 400 | +606 MB | +224 MB |
| 500 | +728 MB | +260 MB |
| 600 | +849 MB | +226 MB |
| End (handles closed) | **+935 MB** | **+209 MB** |

Recycling silently closes and reopens an unedited document between frames once its retained data passes a budget
(about 1.5% of RAM, clamped to 96–256 MB). It ran four times here, and page identity and cached bitmaps are kept.
Documents with unsaved edits are never recycled.

### Memory design targets

| Item | Budget |
|---|---|
| Page bitmap cache | 4% of RAM, clamped to 160–640 MB; a third of that under memory pressure |
| Thumbnail cache | 1.5% of RAM, clamped to 48–384 MB; a third under pressure |
| PDFium retained data per document | 1.5% of RAM, clamped to 96–256 MB, then recycle (48 MB under pressure) |
| Open page handles | 6 per document |
| Full-resolution copies of a rendered page | 1. PDFium renders into native memory, which is copied once into the WPF bitmap and freed |
| Optional subsystems (AI, OCR, Office/LibreOffice, presentations, PDFsharp, Finder pipe) | Not loaded until used |

### Feature timings (from the proof tests)

| Operation | Result |
|---|---|
| Compression, Extreme / Recommended (LibreOffice-made test document with photos) | −83% / −78%, each within 2% of the estimate shown beforehand |
| OCR (Tesseract, 200 dpi scan skewed 1.5°) | Skew detected; 53–67 words recognised in about 2.5 s; searchable text layer added as one undoable step |

## History: problems the benchmarks found and fixed

- **Memory growth on large files.** Visiting every page retained 906 MB. Document recycling was added, and memory
  now stays flat at about 210–260 MB.
- **An oversized page cache.** It filled to 615 MB for 29 pages. The budget was reduced, and scale quantization was
  changed from quarter-octave to eighth-octave steps.
- **Pages briefly blank on tall pages.** Prefetch sometimes missed the next page. It now always includes the next and
  previous page.

## Reproducing

```bash
dotnet build tools/PdfStudio.Bench -c Release -o bench
```

```bash
dotnet bench/PdfStudio.Bench.dll gen-photos photos800.pdf 800
```

```bash
dotnet bench/PdfStudio.Bench.dll gen-text text1000.pdf 1000
```

```bash
dotnet bench/PdfStudio.Bench.dll run photos800.pdf report.md
```

```bash
dotnet bench/PdfStudio.Bench.dll mem photos800.pdf --recycle
```
