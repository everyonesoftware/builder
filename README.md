# Builder

Builder is a Windows-first text editor built around its own document model and text viewport. The first milestone is read-only: open a folder, expand directories in the sidebar, and select a file to view it. You can also open a standalone file.

- **Open Folder** · `Ctrl+Shift+O`
- **Open File** · `Ctrl+O`
- You can pass a file or folder path to `Builder.exe` as its first argument.

The sidebar reads one directory at a time. Directory junctions and other reparse-point directories are displayed but aren't expanded. Folder listing and file decoding run off the UI thread. The viewport formats only the visible lines plus a buffer and supports vertical and horizontal scrolling.

This milestone supports UTF-8 and BOM-marked UTF-16/32 files up to 8 MiB, with at most 32,768 UTF-16 code units per line. Editing, saving, and LSP are not implemented.

## Build and test

Use the .NET 10 SDK on Windows. The local framework-dependent package requires the .NET 10 Desktop Runtime; extract it and run `Builder.exe`.

```sh
dotnet build apps/windows/Builder.Windows -c Release
dotnet run --project tests/Builder.Core.Tests -c Release
dotnet run --project tests/Builder.Windows.Tests -c Release -- apps/windows/Builder.Windows/bin/Release/net10.0-windows/Builder.exe
```

The Windows smoke test needs an interactive desktop and uses the native English folder picker. It drives a separate Builder process against temporary files.

## Releases

| Platform | Download |
| --- | --- |
| Windows x64 | [Latest release](https://github.com/everyonesoftware/builder/releases/latest) |

The shared release workflow builds changed Windows inputs on `main`, verifies the artifact, and publishes a ZIP and SHA-256 checksum. Pull requests run verification without publishing. The version is `0.1.N`, where `N` counts every commit reachable from the exact build SHA, including merged commits. The Windows build uses WindowsCommon's shell-icon MSBuild targets without adding WinUI to the WPF app.

## Layout

- `src/Builder.Core`: platform-neutral directory and document logic; no WPF references.
- `apps/windows/Builder.Windows`: WPF window, native pickers, tree and Builder's custom text viewport. WPF handles glyph shaping, not document layout or editing.
- `tests`: portable core tests and an out-of-process Windows UI Automation smoke test.
