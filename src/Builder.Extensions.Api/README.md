# Builder extension API

Builder-facing extensions use this API, not the editor, Builder.Core, or another language extension. They may use helper libraries such as `Builder.Extensions.Lsp`, and `Builder.Extensions.Files`, which opens local files and folders without following redirections and holds the steps shared by tool installers. Keep the contract platform-neutral and add capabilities as they are needed. These are source-level boundaries, not a sandbox, a compatibility promise for external binaries, or a plugin loader.

## Registering an extension

Every extension implements `IExtension`: its identifier, name, summary and which files it analyzes.

An extension that analyzes one document at a time implements `IDocumentExtension`, which adds an icon and how to create an analyzer. The identifier is permanent, because saved settings and folder approvals are filed under it. The host draws the Extensions page row and folder switch from that description, and applies the user's mode and approval before asking for an analyzer.

An extension that needs its own process names a `WorkerArgument`. The host starts itself again with that argument as a contained process, and calls `RunWorkerAsync` there.

JSON, Markdown, Docker Compose, TypeScript/JavaScript and MSBuild register this way; `BuiltInExtensions` in Builder.Windows is the one place that names them. Smart indentation for JSON is still in the app.

An extension with a language server for a whole folder implements `ILanguageServerExtension`, from `Builder.Extensions.Lsp`: the names its settings and approvals are saved under, its trust warning, which project files it loads, which changes matter to it, and how to create an `ILanguageServer` and a code structure. The host installs the server, supplies the folder and permission, and starts its process. `ILanguageServer` itself is in this API and says nothing about LSP.

An extension whose server analyzes unsaved snapshots, of a whole folder or of one file by itself, implements `ISnapshotLanguageExtension`, also from `Builder.Extensions.Lsp`. It names its server program, which it installs and verifies itself, and says how to serve a folder or a file. The host draws the Extensions row, setup dialog, retry button and Go to Definition, runs the sessions, and starts each server as a single contained process. It throws `ExtensionRejectedException` for a folder it can't serve, and the host then offers single files.

A server may also report new results on its own, answer hover for symbols, and stop when its folder or files are no longer open. An extension that names its own standalone folder, such as a module root, keeps one server per folder. A tool that uses programs already on the computer implements `IGuidedServerTool`: it says what it found and which step comes next, and the host draws one setup dialog from that.

Rust and Go register this way, and `BuiltInExtensions` is the only code in Builder.Windows that names them.

`Builder.Extensions.Go` owns Go: finding or installing the Go SDK and `gopls`, and the `gopls` client. Run its Windows regressions with `Builder.Windows.Tests.dll --go`.

C#/.NET registers as a folder language server and supplies its installer, artwork, block indentation and project card icon. The app draws its Extensions row, setup dialog, menus and messages from that registration, and `BuiltInExtensions` is the only app code that names C#. The app hosts one such extension. The remaining extensions are still described by the app.

`ISourceAnalysisExtension` is the first capability. Builder.Windows implements `IExtensionDocument` and hands the extension a read-only snapshot of the current buffer. The extension returns UTF-16 annotations; the host decides what to apply and how to display it. The host owns extension registration, consent, cancellation, settings, and UI. A document snapshot does not grant workspace or process access through Builder.

`Builder.Extensions.TypeScript` parses TypeScript and JavaScript with its bundled Tree-sitter library, in a worker process for each snapshot. Run its regressions with `Builder.Windows.Tests.dll --web-script`.

A document extension can also say how far to indent after a line (`OpensIndentedBlock`), ask to run again when its file is selected because it reads other open files (`ReadsOtherFiles`), show rows that aren't in the file (`SourceInlay`), and offer definitions to open from a hover (`SourceDefinition`). `Builder.Extensions.MSBuild` uses all four to document project files and trace their properties without evaluating them.

Docker Compose and Markdown are built-in consumers. Markdown also returns a declarative article tree; Builder.Windows renders it as a native preview without loading the tree in a browser. Both engines can be built without the Windows app:

```sh
dotnet build src/Builder.Extensions.Compose -c Release
dotnet build src/Builder.Extensions.Markdown -c Release
```

Run the Windows contract and editor regressions with `Builder.Windows.Tests.dll --compose` and `Builder.Windows.Tests.dll --markdown` after a Release build of the solution.

JSON implements `IAsyncSourceAnalysisExtension` for the same document snapshots and annotations. `Builder.Extensions.Json` owns the JSON worker and the client that speaks to it. `Builder.Extensions.Lsp` frames messages and translates UTF-16 token and diagnostic ranges into API annotations; the API itself knows nothing about LSP. The server speaks LSP on its streams and does not use the editor API. `Builder.Windows` provides the contained `Builder.exe --builtin-json-lsp` process, then renders the result through the same source-annotation path as Compose and Markdown. Run the real worker and editor regressions with `Builder.Windows.Tests.dll --json`.

`Builder.Extensions.PowerShell` owns the PowerShell language service: the Microsoft tools it installs and verifies, and the adapter that delivers PowerShell Editor Services semantic tokens, diagnostics and same-file definitions. It registers as an `ISnapshotLanguageExtension` (in `Builder.Extensions.Lsp`), as Rust does. Builder.Windows lists it, keeps its settings and approvals, draws its setup dialog, starts its contained process and applies navigation to the editor. Build it independently with `dotnet build src/Builder.Extensions.PowerShell -c Release`, or run its live Windows regression with `Builder.Windows.Tests.dll --powershell`.

Language services that work on a whole folder take `IExtensionWorkspace`, which reads files inside one approved folder, and `IExtensionGrant`, which carries the user's permission for that session. The host implements both. `Builder.Extensions.CSharp` is the first user of these contracts; `gopls` reads its folder itself, and Rust reads its folder with `Builder.Extensions.Files`.
