# Builder

Builder is a Windows-first text editor built around its own document model and text viewport. Open a folder in the sidebar or open a standalone file to edit it.

- **Open Folder** · `Ctrl+Shift+O`
- **Terminal** · **View → New Terminal** or `` Ctrl+` `` opens a fresh PowerShell tab. It starts in the workspace folder, or the last active file’s folder when no workspace is open. The tab-strip **+** also opens a terminal and appears only on Search and Terminal tabs. Switch tabs to leave a session running, or close its tab to end it.
- **Open File** · `Ctrl+O`. Select one or more files. Each opens in its own tab; switch between tabs to pick up where you left off, or click a tab’s **×** to close it.
- **Workspace Search** · **View → New Search** or `Ctrl+Shift+F` opens a fresh search tab. Search filenames and text in the open folder (or open documents if there is no folder). Use **All**, **Filenames**, or **Contents** to narrow the results. Select a hit with the arrow keys and press **Enter** to open it; text hits select the matching text. Press **F5** in a search tab to run it again. Each search keeps its own query and results while open.
- **Project Whiteboard** · Open a folder, then choose **View → Project Whiteboard**. Scroll over a card or double-click to look inside; drag the background to pan. Select a card to inspect its links, focus its connections on the map, or jump to its source. Once C#/.NET is approved for the folder, the extension maps C# projects and their references, namespaces, types, members and inheritance. It reads source and project files locally without evaluating projects, restoring packages or starting a language server, and follows saved and unsaved edits. Press **F5** to reread the folder. Calls, conditional builds, custom compile items and other languages are not mapped.
- **Recent files and folders** · In **File**, hover over **Open File…** or **Open Folder…**, or use the arrow at the right of either command. Each flyout lists up to ten recent items, newest first, with their parent paths. Click the command itself for the picker.
- **Taskbar Jump List** · Right-click Builder’s taskbar icon to reopen files and folders opened in Builder. Windows controls whether its **Recent** section is shown.
- **About Builder** · Open from the title-bar **File** menu to see the installed version, repository, and update status. If GitHub can’t provide release metadata without signing in, use the Releases link in About.
- **Extensions** · Open from the title-bar **View** menu. The built-in JSON extension highlights syntax and reports the first syntax error with its line and column. It’s on by default; you can turn it off or on for open `.json` files without restarting Builder.
- **Markdown** · Open a `.md` or `.markdown` file. The built-in extension highlights Markdown and underlines likely mistakes, such as incomplete links and unclosed code fences. Hover over the underline for details. Use the icons at the far right of the tab row to switch between Source, Split and Preview. The extension is on by default and can be toggled from **View → Extensions**.
- **MSBuild** · Open a project file such as `.csproj` or `.vcxproj`, or an MSBuild `.props`, `.targets`, `.projitems`, `.tasks`, or `.overridetasks` file. Hover over an element or a supported attribute name for a description and a link to its Microsoft Learn reference. Descriptions work offline; project-specific element names use the reference for their element type when there is no dedicated article. The extension is on by default and can be toggled from **View → Extensions**. It never evaluates a project, resolves imports, or runs tasks.
- **C#/.NET** · Enable it in **View → Extensions**, then use its three-dot menu → **Set up C#/.NET…** to install Microsoft’s Roslyn Language Server for your account. Setup does not approve any folder. In **Folder extensions**, turn on C#/.NET for the folders you trust. Existing syntax-only approvals do not authorize the server. Without an active Roslyn session for the folder, `.cs` files open as plain text, as do files over 1 Mi UTF-16 code units.
- **PowerShell** · Open a `.ps1`, `.psm1`, or `.psd1` file as plain text until Microsoft PowerShell Editor Services is installed and approved. For diagnostics, semantic colors, and same-file **F12** navigation on x64 Windows, open **View → Extensions** and choose **Set up PowerShell…** from its three-dot menu. Builder installs verified copies of PowerShell Editor Services and PowerShell for your account without changing system settings. Setup does not approve any files or folders. Enable PowerShell through **Folder extensions** in a workspace you trust, or approve an individual standalone file from its editor. Older syntax-only approvals do not authorize the server. Language analysis can load modules; Builder does not load profiles or expose a debugger or console through the extension. Files over 512 Ki UTF-16 code units open as plain text.
- **Docker Compose** · Open `compose.yml`, `compose.yaml`, `docker-compose.yml`, `docker-compose.yaml`, or the corresponding `.override` filename (for example, `compose.override.yaml`). Builder highlights YAML, underlines syntax errors and common mistakes such as duplicate keys and obsolete `version`, and explains common fields on hover with links to Docker’s documentation. It checks unsaved edits offline and can be toggled in **View → Extensions**. It does not run Docker, resolve includes or variables, or validate a merged Compose project. Files over 512 Ki UTF-16 code units still open as plain text.
- **TypeScript / JavaScript** · Open `.ts`, `.tsx`, `.mts`, `.cts`, `.js`, `.jsx`, `.mjs`, or `.cjs` for syntax highlighting and inline syntax errors as you edit. Hover over an underline for details, or over a supported utility type, built-in method, or top-level function for its documentation. Same-file function hovers show the written signature and any preceding JSDoc, including on unambiguous direct calls. The extension is on by default and can be toggled in **View → Extensions**. It works offline without Node.js; it does not run code, read `tsconfig.json`, resolve imports, or type-check. Files over 512 Ki UTF-16 code units still open as plain text.
- **Extension modes** · In **View → Extensions**, set each extension to **Disabled**, **Folder approval**, or **Always enabled**. **Set all extensions** applies the same mode to all eight; **Mixed** means their modes differ. The adjacent info button explains the choices. Existing enabled extensions keep **Folder approval**, and existing disabled extensions stay disabled. Mode changes do not delete saved folder approvals. Offline analysis of files opened on their own remains available unless that extension is disabled.
- **Workspace extensions** · Open a folder to discover matching extensions by filename. A small ring on the bottom-right puzzle button indicates a scan. The button opens **Folder extensions**, where you can approve extensions individually or together. A dash means some are approved. Builder remembers approvals for local folders across restarts; turning a switch off revokes its approval. A different folder at the same path does not inherit approval.
- **Go** · Open and edit `.go` files without installing anything. Turning on Go in **Folder extensions** approves that folder, including when you use the master switch. Only enable Go in folders you trust: analysis runs your Go toolchain. Choosing **Always enabled** for Go requires separate confirmation and allows verified, matching opened folders to use already-installed Go tools without folder approval. Analysis stops when you leave the workspace. Use the three-dot menu on the Go row in **View → Extensions** to install missing tools or choose an existing Go SDK; changing mode never installs anything. Standalone Go files still require their own unsaved approval through **Go · Enable or set up…** in the editor. `gopls` supplies semantic highlighting, diagnostics, and hover documentation. Builder doesn't request dependency downloads during analysis. Files over 512 Ki UTF-16 code units still open as plain text.
- **C# project tools** · In an approved folder, Builder automatically selects a single top-level solution (`.sln` or `.slnx`), or a single top-level `.csproj` if there’s no solution. For other layouts choose **Code → Load C# Project or Solution** and select an entry inside the approved folder. Roslyn supplies semantic highlighting, diagnostics, and hover on open buffers, including unsaved edits. Press **F12** for definition or **Shift+F12** for references. Project analysis needs a compatible .NET SDK and already-restored dependencies; Builder doesn’t request automatic restore. Roslyn can run code when it evaluates projects, so approve only folders whose projects and imports you trust.
- **Edit and save** · Click to place the caret, drag or hold `Shift` to select, and use the standard clipboard and undo shortcuts. Save with `Ctrl+S` or **File → Save**. Builder preserves encoding, BOM, and unchanged line endings, marks unsaved tabs, and refuses to overwrite changes it detects on disk. Close an unsaved tab to choose whether to save, discard, or keep editing.
- **Indentation** · Enter carries forward indentation across blank lines. The JSON, MSBuild and C# extensions can add one level after a scope opener, using nearby indentation where possible. Smart indentation falls back to plain auto-indent when the extension is off, the syntax is unclear, or checking it would require reading more than the first 64 Ki UTF-16 code units.

- **Scroll horizontally** · `Shift` + mouse wheel in the document pane or folder tree.
- You can pass a file or folder path to `Builder.exe` as its first argument.

If Builder is terminated during a save and the file is incomplete, look for a `.builder-recovery-*.json` record in `%LOCALAPPDATA%`. It contains the destination, the previous file bytes (Base64), and their SHA-256 checksum. Decode to a separate recovery file and verify its checksum before deciding which version to keep. Don't overwrite changes another program may have written in the meantime.

The sidebar reads one directory at a time. Directory junctions and other reparse-point directories are displayed but aren't expanded. Folder listing and file decoding run off the UI thread. The viewport formats only the visible lines plus a buffer and supports vertical and horizontal scrolling.

Workspace Search includes unsaved changes in open documents, checks unopened files on local fixed drives, and skips filesystem redirects, unsupported text, and `.git`, `bin`, `obj`, and `node_modules`. It follows folder-local `.gitignore` patterns, not your global Git configuration. Results are capped at 1,000 per search; Builder reports if more matches were found.

For a slow search, click **Copy diagnostics** in the search tab while it is running or after it finishes. The clipboard snapshot includes timings, cache status, and counts, not search text, paths, or file contents. Builder does not save or upload it.

Click a file heading in the content results to collapse or expand its matching lines. The heading keeps its match count, and collapsed files are skipped when you move through results with the arrow keys.

Builder supports UTF-8 and BOM-marked UTF-16/32 files up to 8 MiB. Files with a line longer than 32,768 UTF-16 code units open as read-only plain text without language analysis. You can scroll, select and copy text, or press **Ctrl+F** to find text in the file. Saving editable files requires a regular file on a local NTFS drive. The built-in JSON language server starts on demand in a separate `Builder.exe` process. Disabling the extension or exiting Builder stops it. Highlighting is limited to the first 250,000 tokens per file; syntax checks cover the whole file. Schema validation and third-party extensions are not supported yet.

Markdown preview is rendered locally. It supports GitHub-style tables, task lists, fenced code blocks and strikethrough. It does not execute raw HTML or fetch images; images display their alt text and external link destinations are shown on hover. Files over 512 Ki UTF-16 code units or the preview complexity limit remain readable in Source. The [Markdown Mark](https://github.com/dcurtis/markdown-mark) by Dustin Curtis is bundled with Builder.

## Build and test

Use the .NET 10 SDK on Windows. The local framework-dependent package requires the .NET 10 Desktop Runtime; extract it and run `Builder.exe`.

From Git Bash, run `bash scripts/check.sh` (requires Node.js for the release tests). It builds the solution once and runs the core, non-interactive Windows, and release tests without building again. For a narrower loop, use `bash scripts/check.sh core` or `bash scripts/check.sh windows`.

Run `dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --roslyn-live` to verify the pinned Roslyn download, real language-server requests, and folder approval in Builder with disposable settings and a trusted test solution.

In Bash, run `BUILDER_TEST_PSES_INSTALL=1 dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --powershell` to verify the official PowerShell downloads, live diagnostics and navigation, and approval with disposable settings. Omit the environment variable for the offline/fault-injection checks.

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
