using Builder.Extensions.Api;

namespace Builder.Windows;

internal sealed record ExtensionDocumentSnapshot(string FilePath, string Text) : IExtensionDocument
{
    public string? Project { get; init; }
    public IReadOnlyList<string> OpenFiles { get; init; } = [];
}
