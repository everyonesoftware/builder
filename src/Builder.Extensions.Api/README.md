# Builder extension API

Built-in extensions should follow the same dependency rule as third-party extensions: reference this project, not the editor, Builder.Core, or another extension. Keep the contract platform-neutral and add capabilities as they are needed. These are source-level boundaries, not a sandbox, a compatibility promise for external binaries, or a plugin loader.

`ISourceAnalysisExtension` is the first capability. Builder.Windows implements `IExtensionDocument` and hands the extension a read-only snapshot of the current buffer. The extension returns UTF-16 annotations; the host decides what to apply and how to display it. The host owns extension registration, consent, cancellation, settings, and UI. A document snapshot does not grant workspace or process access through Builder.

Docker Compose and Markdown are built-in consumers. Markdown also returns a declarative article tree; Builder.Windows renders it as a native preview without loading the tree in a browser. Both engines can be built without the Windows app:

```sh
dotnet build src/Builder.Extensions.Compose -c Release
dotnet build src/Builder.Extensions.Markdown -c Release
```

Run the Windows contract and editor regressions with `Builder.Windows.Tests.dll --compose` and `Builder.Windows.Tests.dll --markdown` after a Release build of the solution.
