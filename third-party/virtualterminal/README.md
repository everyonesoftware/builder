# Temporary VirtualTerminal.WPF patches

Builder uses `VirtualTerminal.WPF` `1.14.0-builder.selection.2` from `packages/`, built from [VirtualTerminal v1.14.0](https://github.com/Rikitav/VirtualTerminal/tree/b5540d0196999432a6baa2a1573027e2ba9e0f4d). `terminal-selection.patch` preserves readable selection colors. `terminal-automation.patch` initializes the accessibility peer without raising events until WPF can provide an event source. `terminal-packaging.patch` pins the stock `VirtualTerminal` decoder to 1.14.0 from NuGet rather than stamping the decoder dependency with Builder's local package version. Builder copies upstream's Apache 2.0 license into the installer and portable ZIP.

To rebuild on Windows, check out the upstream commit above, apply all three patches with `git apply`, then run from upstream's checkout:

```sh
dotnet pack src/VirtualTerminal.WPF/VirtualTerminal.WPF.csproj -c Release -p:GeneratePackageOnBuild=false -p:PackageVersion=1.14.0-builder.selection.2 -o local-feed
```

SHA-256 of the checked-in `1.14.0-builder.selection.2` package: `cf290db045cde9c0a1f3a332ec738c068617e62dcba20b9d21b4244214d8b887`. Do not replace this version's bytes; bump the local suffix if a patch changes. Once upstream passes both `--terminal-selection` and `--terminal-automation`, switch back to the upstream package, remove the extra restore source and this directory, and run Builder's Windows suite.
