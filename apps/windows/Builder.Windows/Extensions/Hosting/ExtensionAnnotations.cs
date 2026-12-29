using Api = Builder.Extensions.Api;

namespace Builder.Windows.Extensions;

// Maps the extension API's annotations onto the editor's viewport types.
internal static class ExtensionAnnotations
{
    internal static HighlightSpan[] ToViewport(this Api.SourceHighlight[] highlights) =>
        [.. highlights.Select(span => new HighlightSpan(span.Start, span.Length, span.Kind switch
        {
            Api.SourceHighlightKind.Keyword => 0,
            Api.SourceHighlightKind.QuotedValue => 1,
            Api.SourceHighlightKind.Comment => 2,
            _ => 3,
        }))];

    internal static SourceDiagnostic[] ToViewport(this Api.SourceDiagnostic[] diagnostics) =>
        [.. diagnostics.Select(item => new SourceDiagnostic(item.Start, item.Length, item.Message, item.IsError))];

    internal static DocumentationSpan? ToViewport(this Api.SourceSymbolHover? hover) => hover is { } value
        ? new(value.Start, value.Length, new(value.Title, value.Description, null, Signature: value.Signature))
        : null;
}
