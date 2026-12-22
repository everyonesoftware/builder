using Builder.Extensions.Api;

namespace Builder.Windows;

internal sealed record ExtensionDocumentSnapshot(string FilePath, string Text) : IExtensionDocument;
