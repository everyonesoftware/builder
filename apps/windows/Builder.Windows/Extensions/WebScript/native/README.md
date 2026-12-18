# TypeScript and JavaScript syntax parsers (Windows x64)

`Builder.WebScript.Native.dll` bundles the Tree-sitter runtime and the JavaScript (including JSX), TypeScript, and TSX grammars. Builder loads it only in a headless analysis worker. The DLL contains neither Node.js nor a JavaScript engine. Builder ships the two grammar licenses beside it and shares the identical runtime license with the PowerShell parser.

| GitHub source archive | Revision | SHA-256 of `codeload` tarball |
| --- | --- | --- |
| `tree-sitter/tree-sitter` | `v0.25.10` | `ad5040537537012b16ef6e1210a572b927c7cdc2b99d1ee88d44a7dcdc3ff44c` |
| `tree-sitter/tree-sitter-javascript` | `v0.25.0` | `9712fc283d3dc01d996d20b6392143445d05867a7aad76fdd723824468428b86` |
| `tree-sitter/tree-sitter-typescript` | `v0.23.2` | `2c4ce711ae8d1218a3b2f899189298159d672870b5b34dff5d937bed2f3e8983` |

Use Zig `0.14.0-dev.2456+a68119f8f` on Windows (npm package `@ryoppippi/zig-win32-x64@0.14.0-dev.2456`, integrity `sha512-Zezpm3whKJSKst4HMF81uxBzPpq/Rw2akHw7qjhRkRpPTLtb9Hmy4IUKjcJ1+IxIW9WXK9rRSeLQGJzTGentCA==`). From a clean directory containing the extracted archives and `builder-web-script.def`, run in Bash with Zig on `PATH`:

```sh
set -e
r=tree-sitter-0.25.10/lib
j=tree-sitter-javascript-0.25.0/src
t=tree-sitter-typescript-0.23.2
# Compile each grammar with its own generated headers before linking.
for grammar in "$j" "$t/typescript/src" "$t/tsx/src"; do
  name=${grammar%/src}; name=${name##*/}
  for unit in parser scanner; do
    zig cc -target x86_64-windows-gnu -O2 -DNDEBUG -I"$grammar" \
      -c "$grammar/$unit.c" -o "$name-$unit.o"
  done
done
zig cc -target x86_64-windows-gnu -O2 -DNDEBUG -shared \
  -I"$r/include" -I"$r/src" "$r/src/lib.c" *-parser.o *-scanner.o \
  builder-web-script.def -o Builder.WebScript.Native.dll
```

The checked-in DLL has SHA-256 `4743d06ce1bbb6524c541bd8a79c9bc75bd66cccf5e41113b0b539692f1033b3`. When updating it, verify all three grammars in the Windows document-view tests and confirm the published app contains the DLL and licenses.
