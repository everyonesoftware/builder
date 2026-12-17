# PowerShell syntax parser (Windows x64)

`Builder.PowerShell.Native.dll` contains the Tree-sitter runtime and the standalone PowerShell grammar. It does not contain or invoke the PowerShell engine. The library is loaded only by Builder's headless analysis worker. Both MIT licenses ship with Builder.

| Input | Revision | SHA-256 of GitHub `codeload` tarball |
| --- | --- | --- |
| `tree-sitter/tree-sitter` | `v0.25.10` | `ad5040537537012b16ef6e1210a572b927c7cdc2b99d1ee88d44a7dcdc3ff44c` |
| `airbus-cert/tree-sitter-powershell` | `65ea6919e816a7ac142acec7ee72757f89db8439` (`0.26.6`) | `ce077de1a8537476750152afa984346a65519b7b795348cc8fb7f1e0e28e4a4a` |

Build on Windows with Zig `0.14.0-dev.2456+a68119f8f` (npm package `@ryoppippi/zig-win32-x64@0.14.0-dev.2456`, integrity `sha512-Zezpm3whKJSKst4HMF81uxBzPpq/Rw2akHw7qjhRkRpPTLtb9Hmy4IUKjcJ1+IxIW9WXK9rRSeLQGJzTGentCA==`). From the directory containing the extracted sources, with the export definition copied next to them, run in Bash:

```sh
r=tree-sitter-0.25.10/lib
g=tree-sitter-powershell-65ea6919e816a7ac142acec7ee72757f89db8439
zig cc -target x86_64-windows-gnu -O2 -DNDEBUG -shared \
  -I"$r/include" -I"$r/src" -I"$g/src" "$r/src/lib.c" \
  "$g/src/parser.c" "$g/src/scanner.c" builder-powershell.def \
  -o Builder.PowerShell.Native.dll
```

The checked-in DLL has SHA-256 `b6d925850c791003dd94c737ddebed94418e9c4d7f325dcf05f77cde67d1cc80`. When updating it, run the Windows document-view tests and verify the published worker along with both license files.
