using Builder.Extensions.Api;
using Builder.Extensions.Compose;
using Builder.Extensions.CSharp;
using Builder.Extensions.Go;
using Builder.Extensions.Json;
using Builder.Extensions.Lsp;
using Builder.Extensions.Markdown;
using Builder.Extensions.MSBuild;
using Builder.Extensions.Oak;
using Builder.Extensions.PowerShell;
using Builder.Extensions.Rust;
using Builder.Extensions.TypeScript;

namespace Builder.Windows;

// The one place the app names the extensions that describe themselves.
internal static class BuiltInExtensions
{
    // Their order is the order they're listed in.
    internal static IReadOnlyList<IDocumentExtension> Documents { get; } =
        [new JsonExtension(), new MarkdownExtension(), new ComposeExtension(), new OakExtension(),
            new TypeScriptExtension(), new MSBuildExtension()];

    internal static ILanguageServerExtension ProjectServer { get; } = new CSharpExtension();

    internal static IReadOnlyList<ISnapshotLanguageExtension> SnapshotServers { get; } =
        [new GoExtension(), new PowerShellExtension(), new RustExtension()];
}
