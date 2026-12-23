# Builder extension API

Builder-facing extensions use this API, not the editor, Builder.Core, or another language extension. They may use helper libraries such as `Builder.Extensions.Lsp`. Keep the contract platform-neutral and add capabilities as they are needed. These are source-level boundaries, not a sandbox, a compatibility promise for external binaries, or a plugin loader.

`ISourceAnalysisExtension` is the first capability. Builder.Windows implements `IExtensionDocument` and hands the extension a read-only snapshot of the current buffer. The extension returns UTF-16 annotations; the host decides what to apply and how to display it. The host owns extension registration, consent, cancellation, settings, and UI. A document snapshot does not grant workspace or process access through Builder.

Docker Compose and Markdown are built-in consumers. Markdown also returns a declarative article tree; Builder.Windows renders it as a native preview without loading the tree in a browser. Both engines can be built without the Windows app:

```sh
dotnet build src/Builder.Extensions.Compose -c Release
dotnet build src/Builder.Extensions.Markdown -c Release
```

Run the Windows contract and editor regressions with `Builder.Windows.Tests.dll --compose` and `Builder.Windows.Tests.dll --markdown` after a Release build of the solution.

JSON implements `IAsyncSourceAnalysisExtension` for the same document snapshots and annotations. `Builder.Extensions.Json` owns the JSON worker and the client that speaks to it. `Builder.Extensions.Lsp` frames messages and translates UTF-16 token and diagnostic ranges into API annotations; the API itself knows nothing about LSP. The server speaks LSP on its streams and does not use the editor API. `Builder.Windows` starts and stops `Builder.exe --builtin-json-lsp`, then renders the result through the same source-annotation path as Compose and Markdown. Go still shares stream framing but does not use the snapshot API; workspace language services need a separate capability. Run the real worker and editor regressions with `Builder.Windows.Tests.dll --json`.

The PowerShell adapter uses `IAsyncSourceAnalysisExtension` to deliver Microsoft PowerShell Editor Services semantic tokens and diagnostics. Same-file definition navigation is a separate live LSP request owned by the host.
