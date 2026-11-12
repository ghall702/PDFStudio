# Finder for Windows integration

PDF Studio works with Finder for Windows, using the published integration library and protocol. It uses the
same `FinderForWindows.Integration` client library Finder publishes, vendored unchanged from Finder commit
`faf8c539`; see `external/FinderForWindows.Integration/VENDORED.md`. That library depends on
`DownloadDock.Integration`, a submodule pinned to the same commit Finder pins.

## What it does

| Feature | How | Fallback |
|---|---|---|
| Open / Save / Choose folder dialogs | `FinderFilePicker` (File Picker API 1), with `Fallback = NativeDialog` | The Windows common file dialog (`NativeFileDialog`), with no warning or prompt |
| **Show in Finder** (tab menu, recents, export toasts) | `revealFile` over Finder's named pipe (`ResilientIntegrationClient`) | Finder's command line, only from its registered and validated path and only if it allows launching by peers; otherwise File Explorer `/select,` |
| **Open folder in Finder** | `openFolder` | Same chain |
| Exports appear in Finder | `filesReceived` (kind `export`, highlighted) after every export, OCR output, conversion, image extraction and presentation | None; skipped silently |
| Colour tags | Edited from the tab menu, and optionally added to every exported file. Stored in Finder's NTFS stream `FinderForWindows.Tags`; the file's last-write time is preserved | Tags are unavailable on non-NTFS volumes |

The whole integration is optional.

- **Settings ▸ Finder Integration** has switches for:
  - using Finder dialogs
  - starting Finder if needed
  - notifying Finder after export
  - tagging exported files, and which colour to use
- Labels say **File Explorer** instead of **Finder** when Finder isn't installed or the integration is off.
- The client connects lazily on first use and reconnects if Finder starts later or restarts. No thread is busy while
  idle.

## Not verified here

The protocol contracts compile against the real library. The end-to-end round trip with a running Finder couldn't be
exercised in this Linux build environment; see [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md).
