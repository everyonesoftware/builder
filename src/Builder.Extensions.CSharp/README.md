# Builder C# extension

Builder's adapter for Microsoft's Roslyn Language Server. It owns what is specific to C#: which files are C#, projects or solutions, which one to load by default, how Roslyn is started and configured, and how its replies become Builder annotations.

The host supplies the rest through the shared contracts, and the adapter never touches the editor or the Windows app:

| Contract | Host's job |
| --- | --- |
| `IExtensionWorkspace` | The approved folder: resolve paths inside it, and hold files so they can't change while Roslyn reads them. |
| `IExtensionGrant` | The user's permission. It is checked at process start and, for project loads and disk snapshots, as each message is written. |
| `IGuardedLspClientTransport` | A contained language server process. |

Builder.Windows still owns installing and verifying Roslyn, settings and approval, the C# menus and the results panel.

Loading a project lets Roslyn evaluate it, which can run its code. The workspace contract is a source-level boundary, not a sandbox.

Run the live checks with `Builder.Windows.Tests.dll --roslyn-live`.
