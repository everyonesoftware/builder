# Builder C# extension

Builder's adapter for Microsoft's Roslyn Language Server. It owns what is specific to C#: which files are C#, projects or solutions, which one to load by default, installing and verifying Roslyn, how it is started and configured, how its replies become Builder annotations, block indentation and the artwork.

The host supplies the rest through the shared contracts, and the adapter never touches the editor or the Windows app:

| Contract | Host's job |
| --- | --- |
| `IExtensionWorkspace` | The approved folder: resolve paths inside it, and hold files so they can't change while Roslyn reads them. |
| `IExtensionGrant` | The user's permission. It is checked at process start and, for project loads and disk snapshots, as each message is written. |
| `IGuardedLspClientTransport` | A contained language server process. |

Builder.Windows owns settings, approval, the setup dialog, the menus and the results panel. It names them from the extension's registration.

The code structure behind Project Whiteboard is read from source without running anything. It maps projects and their types, including nested types, and links types within one project: inheritance, implementation, what a type stores (instance fields, automatic properties and record parameters, including the elements of arrays and collections), and other mentions of a type by name. The host also gives it a cache file for each folder, under Builder's settings in `CodeStructure`. It keeps the names and positions of declarations with a hash of each file they came from, and reuses them only while those hashes match. Deleting it is safe.

Loading a project lets Roslyn evaluate it, which can run its code. The workspace contract is a source-level boundary, not a sandbox.

Run the live checks with `Builder.Windows.Tests.dll --roslyn-live`.
