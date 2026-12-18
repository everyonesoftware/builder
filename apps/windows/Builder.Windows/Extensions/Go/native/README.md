# Go syntax grammar (Windows x64)

`Builder.Go.Native.dll` contains only the Tree-sitter Go grammar. The headless Go worker loads it from the application directory and uses the Tree-sitter 0.25.10 runtime already bundled in `Builder.WebScript.Native.dll`. Neither DLL contains the Go toolchain. The grammar license beside this file and the shared runtime license ship with Builder.

| GitHub source archive | Revision | SHA-256 of `codeload` tarball |
| --- | --- | --- |
| `tree-sitter/tree-sitter-go` | `v0.25.0` | `2dc241b97872c53195e01b86542b411a3c1a6201d9c946c78d5c60c063bba1ef` |

Use Zig `0.14.0-dev.2456+a68119f8f` on Windows (npm package `@ryoppippi/zig-win32-x64@0.14.0-dev.2456`, integrity `sha512-Zezpm3whKJSKst4HMF81uxBzPpq/Rw2akHw7qjhRkRpPTLtb9Hmy4IUKjcJ1+IxIW9WXK9rRSeLQGJzTGentCA==`). From the directory containing the extracted archive, run in Bash:

```sh
g=tree-sitter-go-0.25.0
zig cc -target x86_64-windows-gnu -O2 -DNDEBUG -shared \
  -I"$g/src" "$g/src/parser.c" -o Builder.Go.Native.dll
```

The checked-in DLL has SHA-256 `95f9de822faaa99e644ac7b36d0bb2c70f3ccba34545871e0970bf774d5edcdd`. After updating it, run the focused Windows `--go` tests against the extracted publish payload as well as the normal build output.
