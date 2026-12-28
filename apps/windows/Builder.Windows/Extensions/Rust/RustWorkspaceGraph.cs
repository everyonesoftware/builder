using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Builder.Windows.Extensions;

// Inline rust-project.json payload, independent of how trusted metadata was produced.
internal sealed record RustWorkspaceGraph(
    [property: JsonPropertyName("crates")] ImmutableArray<RustWorkspaceCrate> Crates,
    [property: JsonIgnore] string RootDirectory)
{
    internal JsonElement ToJson() => JsonSerializer.SerializeToElement(this);
}

internal sealed record RustWorkspaceCrate(
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("root_module")] string RootModule,
    [property: JsonPropertyName("edition")] string Edition,
    [property: JsonPropertyName("is_workspace_member")] bool IsWorkspaceMember,
    [property: JsonPropertyName("source")] RustWorkspaceSource Source,
    [property: JsonPropertyName("deps")] ImmutableArray<RustWorkspaceDependency> Dependencies);

internal sealed record RustWorkspaceSource(
    [property: JsonPropertyName("include_dirs")] ImmutableArray<string> IncludeDirectories,
    [property: JsonPropertyName("exclude_dirs")] ImmutableArray<string> ExcludeDirectories);

internal sealed record RustWorkspaceDependency(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("crate")] int CrateIndex);
