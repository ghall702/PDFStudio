# Building PDF Studio

## Requirements

- Windows 10 2004+ / Windows 11, x64 or ARM64
- .NET 8 SDK (`global.json` pins 8.0.400 and rolls forward)
- Optional: Inno Setup 6 (installer), Tesseract (the OCR test and the alternative OCR engine)

Clone with submodules. `external/DownloadDock` is a submodule that the vendored Finder integration library depends on.

```powershell
git clone --recurse-submodules https://github.com/ghall702/PDFStudio.git
```

## Projects

| Project | Target | Purpose |
|---|---|---|
| `src/PdfStudio.Core` | `net8.0` | Engine: PDFium bindings, documents, editing, rendering scheduler/cache, tools, OCR, conversion, AI, presentations. Has no UI dependency and runs on Windows and Linux. |
| `src/PdfStudio.App` | `net8.0-windows10.0.19041.0` | WPF application (`PDFStudio.exe`) |
| `tests/PdfStudio.Core.Tests` | `net8.0` | xUnit proof tests on real documents |
| `tools/PdfStudio.Bench` | `net8.0` | Headless performance and memory harness |
| `external/FinderForWindows.Integration` | `net8.0` | Vendored Finder client library (see its `VENDORED.md`) |

## Commands

```powershell
dotnet test tests/PdfStudio.Core.Tests -c Release
```

```powershell
dotnet run --project src/PdfStudio.App
```

Self-contained publish with ReadyToRun (repeat with `-r win-arm64` for ARM):

```powershell
dotnet publish src/PdfStudio.App -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o publish/win-x64
```

Installer (output in `artifacts/`):

```powershell
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.0 /DSourceDir=..\publish\win-x64 /DArch=x64 installer\PDFStudio.iss
```

### Benchmarks

```powershell
dotnet build tools/PdfStudio.Bench -c Release -o bench
```

```powershell
dotnet bench/PdfStudio.Bench.dll gen-photos big.pdf 800
```

```powershell
dotnet bench/PdfStudio.Bench.dll run big.pdf report.md
```

```powershell
publish/win-x64/PDFStudio.exe --benchmark big.pdf --out app-benchmark.json --seconds 20 --speed 3000
```

UI self-test (i ♡ tools registry, search, dashboard layout at several widths and scaling factors, every tool window):

```powershell
publish/win-x64/PDFStudio.exe --selftest ui-selftest.json
```

`gen-photos` makes an 800 MB photo PDF and `run` runs the engine benchmark. The last command is the real-app
benchmark: it opens a WPF window, measures, writes JSON and exits.

## CI

`.github/workflows/build.yml` runs on every push:

- **windows-latest:** tests (with Tesseract), x64 and ARM64 self-contained publishes, both installers, the engine
  benchmark on generated 1,000-page and 400 MB PDFs, and the real-app `--benchmark`. The app benchmark is allowed to
  fail on runners without an interactive desktop.
- **ubuntu-latest:** engine tests, plus a compile check of the WPF project.

Installers and benchmark results are uploaded as build artifacts.

## Releasing

Change `release/version.txt` and push. The **Release** workflow (`.github/workflows/release.yml`) runs on
`windows-latest`:

1. Runs the tests.
2. Publishes x64 and ARM64 builds and compiles both installers.
3. Runs `PDFStudio.exe --screenshots` to capture the main screens, and commits them to `docs/screenshots`.
4. Creates the GitHub Release `v<version>`, with the installers and screenshots attached and `release/notes.md` as its
   description.

## The installer

- Installs per user by default, with no admin prompt. An all-users option is offered.
- Registers the `PDFStudio.Document` ProgID and adds PDF Studio to **Open with**.
- Adds a Default apps entry under `RegisteredApplications`, plus App Paths.
- Can open **Settings ▸ Default apps ▸ PDF Studio**. Windows 10 and 11 require the user to confirm a default PDF app
  themselves.
- Uninstalling removes the registration and caches. Settings, signatures and the encrypted key are kept until the
  user chooses **Settings ▸ Privacy ▸ Delete all local data**.

The installer is not code-signed, because no certificate was purchased. Windows SmartScreen will warn on first run
until it is signed.
