# Builder Go extension

Builder's `gopls` client supplies semantic highlights, hover and diagnostics
for unsaved Go files. It does not offer Go to Definition.

`GoExtension` registers as an `ISnapshotLanguageExtension` (in `Builder.Extensions.Lsp`). The host
draws the Extensions row, folder switch and setup dialog, asks for consent, runs the sessions and
starts the process. A folder with a `go.work` file is served as that workspace. A single file is
served from its nearest module.

Builder does not pin a Go or `gopls` download as it does other language servers. The extension
uses the Go SDK and `gopls` already on the computer, and its setup steps can install either one.
Enabling Go lets `gopls` run the Go toolchain, so only enable it in folders you trust.

## Checks

Build the solution in Release, then run:

```text
dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --go
```

To run that check against a real server as well, set `BUILDER_TEST_GO` to `go.exe` and
`BUILDER_TEST_GOPLS` to `gopls.exe` first.
