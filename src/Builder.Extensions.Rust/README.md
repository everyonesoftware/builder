# Builder Rust extension

Builder's portable `rust-analyzer` LSP adapter supplies semantic highlights, plaintext hover, native diagnostics, and definition locations for unsaved Rust snapshots. A workspace session can warm up before any document opens and maintain separate overlays for multiple files. A standalone session uses a single synthetic crate whose `.rs` file is staged in a private directory by the host; neither the original path nor its neighboring project is sent to the server. Same-file definitions are mapped back to the editor's original path.

This project also pins, installs and verifies `rust-analyzer`, and builds the sealed workspace graph from `Cargo.toml` files (see [WorkspaceGraph.md](WorkspaceGraph.md)). The host owns permission checks and process lifetime. Builder.Windows still draws Rust's Extensions row and setup dialog, runs its folder and standalone sessions, and handles Go to Definition. For production workspace analysis, the adapter sends that graph inline in `linkedProjects`. It does not pass a path to a Cargo manifest or ask rust-analyzer to discover a Cargo workspace. The graph carries the in-tree crate roots and dependency edges, so overlays and definitions keep the original source paths. The adapter turns off procedural macro expansion, Cargo build scripts, check-on-save, and cache priming in its initial configuration. A quiescent server with a failed project load faults startup and stops the worker; a missing standard library warning alone does not. Diagnostics are pulled for the synchronized overlay, and responses from a replaced or closed overlay are discarded. An editor request can be canceled without stopping shared startup. Revoking the session stops the worker, including a worker returned after revocation but before the launch callback finished.

The inline graph is not a filesystem sandbox. rust-analyzer still reads unopened source modules, reads or watches `rust-analyzer.toml`, and may try compiler probes for target configuration and layout. The restricted worker cannot start compiler processes. In-tree navigation works without a sysroot, but standard-library resolution may be unavailable.

## Live Windows check

Build `tests/Builder.Windows.Tests` in Release, then run:

```text
dotnet tests/Builder.Windows.Tests/bin/Release/net10.0-windows/Builder.Windows.Tests.dll --rust-lsp <absolute-path-to-rust-analyzer.exe>
```

Use the trusted pinned standalone `rust-analyzer` executable. The fixture uses Builder's normal Windows LSP transport and tests standalone isolation, UTF-16 offsets, native diagnostics and stale-reply rejection, definition mapping, and revocation. It also starts a single-process inline workspace worker, creates and read-locks invalid parent Cargo files after process creation, and tests exact cross-crate definitions and unsaved hover without Cargo or rustc. Removing only the graph's dependency edge must break cross-crate navigation. `BUILDER_TEST_RUST_WORKSPACE=1` additionally runs the legacy explicit-Cargo controls with trusted `cargo` and `rustc` on `PATH`; the production host does not use that path. The fixture does not install or configure tools on the host.
