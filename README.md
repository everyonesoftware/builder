# Builder

Builder is a Windows-first text editor built around its own document model and text viewport. The first milestone is read-only: open a folder, expand directories in the sidebar, and select a file to view it. You can also open a standalone file.

- **Open Folder** · `Ctrl+Shift+O`
- **Open File** · `Ctrl+O`. Select one or more files. Each opens in its own tab; switch between tabs to pick up where you left off, or click a tab’s **×** to close it.
- **Recent files and folders** · In **File**, hover over **Open File…** or **Open Folder…**, or use the arrow at the right of either command. Each flyout lists up to ten recent items, newest first, with their parent paths. Click the command itself for the picker.
- **Taskbar Jump List** · Right-click Builder’s taskbar icon to reopen files and folders opened in Builder. Windows controls whether its **Recent** section is shown.
- **About Builder** · Open from the title-bar **File** menu to see the installed version, repository, and update status. If GitHub can’t provide release metadata without signing in, use the Releases link in About.
- **Extensions** · Open from the title-bar **View** menu. The built-in JSON extension highlights syntax and reports the first syntax error with its line and column. It’s on by default; you can turn it off or on for open `.json` files without restarting Builder.
- **Markdown** · Open a `.md` or `.markdown` file. The built-in extension highlights Markdown and underlines likely mistakes, such as incomplete links and unclosed code fences. Hover over the underline for details. Use the icons at the far right of the tab row to switch between Source, Split and Preview. The extension is on by default and can be toggled from **View → Extensions**.
- **MSBuild** · Open a project file such as `.csproj` or `.vcxproj`, or an MSBuild `.props`, `.targets`, `.projitems`, `.tasks`, or `.overridetasks` file. Hover over an element or a supported attribute name for a description and a link to its Microsoft Learn reference. Descriptions work offline; project-specific element names use the reference for their element type when there is no dedicated article. The extension is on by default and can be toggled from **View → Extensions**. It never evaluates a project, resolves imports, or runs tasks.
- **Scroll horizontally** · `Shift` + mouse wheel in the document pane or folder tree.
- You can pass a file or folder path to `Builder.exe` as its first argument.

The sidebar reads one directory at a time. Directory junctions and other reparse-point directories are displayed but aren't expanded. Folder listing and file decoding run off the UI thread. The viewport formats only the visible lines plus a buffer and supports vertical and horizontal scrolling.

This milestone supports UTF-8 and BOM-marked UTF-16/32 files up to 8 MiB, with at most 32,768 UTF-16 code units per line. Editing and saving are not implemented. The built-in JSON language server starts on demand in a separate `Builder.exe` process. Disabling the extension or exiting Builder stops it. Highlighting is limited to the first 250,000 tokens per file; syntax checks cover the whole file. Schema validation and third-party extensions are not supported yet.

Markdown preview is rendered locally. It supports GitHub-style tables, task lists, fenced code blocks and strikethrough. It does not execute raw HTML or fetch images; images display their alt text and external link destinations are shown on hover. Files over 512 Ki UTF-16 code units or the preview complexity limit remain readable in Source. The [Markdown Mark](https://github.com/dcurtis/markdown-mark) by Dustin Curtis is bundled with Builder.

## Build and test

Use the .NET 10 SDK on Windows. The local framework-dependent package requires the .NET 10 Desktop Runtime; extract it and run `Builder.exe`.

From Git Bash, run `bash scripts/check.sh` (requires Node.js for the release tests). It builds the solution once and runs the core, non-interactive Windows, and release tests without building again. For a narrower loop, use `bash scripts/check.sh core` or `bash scripts/check.sh windows`.

The full native smoke test needs an isolated interactive Windows desktop and uses the native English folder picker. After building with `bash scripts/check.sh windows`, run:

```sh
dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll apps/windows/Builder.Windows/bin/Release/net10.0-windows/Builder.exe
```

The smoke test drives a separate Builder process against temporary files. The release gate runs the render tests separately, then exercises the packaged installer and its installed executable.

## Releases

| Platform | Download |
| --- | --- |
| Windows x64 | [Setup.exe or portable ZIP](https://github.com/everyonesoftware/builder/releases/latest) |

Run Setup for a per-user installation with a shortcut under **Everyone Software** in the Start menu and an entry under **Settings → Apps → Installed apps**. Setup checks for the .NET 10 Desktop Runtime; the portable ZIP still requires it separately. Background updates are not enabled.

The shared release workflow tests Setup on Windows, then publishes it alongside the portable ZIP, with SHA-256 checksums for both. Pull requests run verification without publishing. The version is `0.1.N`, where `N` counts every commit reachable from the exact build SHA, including merged commits. The Windows build uses WindowsCommon's shell-icon MSBuild targets without adding WinUI to the WPF app.

## Layout

- `src/Builder.Core`: platform-neutral directory and document logic; no WPF references.
- `apps/windows/Builder.Windows`: WPF window, native pickers, tree and Builder's custom text viewport. WPF handles glyph shaping, not document layout or editing.
- `tests`: portable core tests and an out-of-process Windows UI Automation smoke test.
