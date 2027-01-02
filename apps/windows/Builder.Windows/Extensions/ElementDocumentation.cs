using Builder.Extensions.Api;

namespace Builder.Windows.Extensions;

// What a hover card shows.
internal sealed record ElementDocumentation(string Name, string Description, Uri? Link,
    SourceDefinition[]? Definitions = null, string? Project = null,
    string LinkLabel = "Microsoft Learn documentation", string? Signature = null);

internal readonly record struct DocumentationSpan(int Start, int Length,
    ElementDocumentation Documentation);

// A row shown between source lines that isn't part of the file.
internal sealed record Inlay(int Offset, bool BeforeLine, string Text, ElementDocumentation Help);
