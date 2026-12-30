using Builder.Extensions.Api;
using Builder.Extensions.Compose;
using Builder.Extensions.Json;
using Builder.Extensions.Markdown;

namespace Builder.Windows;

// The one place the app names the extensions that describe themselves. Their order is the order they're listed in.
internal static class BuiltInExtensions
{
    internal static IReadOnlyList<IDocumentExtension> Documents { get; } =
        [new JsonExtension(), new MarkdownExtension(), new ComposeExtension()];
}
