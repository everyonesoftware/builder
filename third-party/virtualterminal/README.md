# Temporary VirtualTerminal.WPF selection patch

Builder uses `VirtualTerminal.WPF` `1.14.0-builder.selection.1` from `packages/` until a fixed upstream release is available. It is built from [VirtualTerminal v1.14.0](https://github.com/Rikitav/VirtualTerminal/tree/b5540d0196999432a6baa2a1573027e2ba9e0f4d) plus `terminal-selection.patch`. The patch changes only the WPF renderer; the terminal decoder is stock `VirtualTerminal` 1.14.0 from NuGet. The package contains upstream's Apache 2.0 license, which Builder copies into its installer and portable ZIP.

To rebuild on Windows, check out the upstream commit above, apply `terminal-selection.patch` with `git apply`, then run from upstream's checkout:

```sh
dotnet pack src/VirtualTerminal.WPF/VirtualTerminal.WPF.csproj -c Release -p:PackageVersion=1.14.0-builder.selection.1 -o local-feed
```

SHA-256 of the checked-in `.nupkg`: `7f3fd278a17ea9ae6cbc88ecaefe996b5af5d6f884cdf7330697697994772805`. Do not replace this version's bytes; bump the local suffix if the patch changes. When switching to an upstream fix, remove the extra restore source and this directory, then run Builder's Windows suite. `TerminalSelectionTests` is the regression gate for both the patched and upstream renderer.
