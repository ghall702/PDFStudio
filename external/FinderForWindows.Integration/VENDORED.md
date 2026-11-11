# Vendored: FinderForWindows.Integration

Source: `ghall702/Finder`, branch `claude/magical-shannon-2bf1zy`, commit `faf8c53955c2e66172d65a91def455dfd5c40ad3`,
folder `src/FinderForWindows.Integration` (the client library for the Finder File Picker API 1).

The Finder repository is private and the library is published from a feature branch, so a Git submodule would make
PDF Studio's CI depend on a private-repo token. The files are copied **unchanged**; only the `.csproj` was edited:
the `DownloadDock.Integration` project reference points at this repository's `external/DownloadDock` submodule
(pinned to the same commit Finder pins, `96b3f71`), and Finder's own `InternalsVisibleTo` test entries were removed.

To update: copy the `.cs` files from the newer Finder commit and update the commit above. Do not edit them here.
