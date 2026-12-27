# Builder Rust extension

This first slice is a portable client for `rust-analyzer` over Builder's shared LSP transport. It reads one `.rs` snapshot at a time and returns semantic highlights and hover text for unsaved edits. It does not save the document. The Windows smoke test launches the real server in Builder's normal kill-on-close extension job.

The adapter models one synthetic crate without a Cargo project. Cargo build scripts, check-on-save, and procedural macro expansion are disabled; the server may still probe its Rust toolchain. This is not a sandbox. The adapter is not registered in the editor yet. Before wiring it in, the host needs explicit tool setup and approval, an isolated working directory for standalone analysis, and cancellation/cleanup when the document closes or permission is revoked. Keep server hover text inert in the editor. Cargo workspace analysis and diagnostics are not implemented in this slice.

## Live Windows check

Build `tests/Builder.Windows.Tests` in Release, then run:

```text
dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --rust-lsp <absolute-path-to-rust-analyzer.exe>
```

Use a trusted standalone executable. The test uses a disposable workspace and does not install or configure Rust tools. It checks semantic highlighting, UTF-16 hover after a supplementary character, unsaved edits, and worker teardown.
