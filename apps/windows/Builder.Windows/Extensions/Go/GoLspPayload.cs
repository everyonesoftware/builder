using System.Text.Json;
using Builder.Extensions.Lsp;

namespace Builder.Windows.Extensions;

internal static class GoLspPayload
{
    internal static string[] TokenTypes => LspEditorPayload.TokenTypes;
    internal static string[] TokenModifiers => LspEditorPayload.TokenModifiers;

    internal static HighlightSpan[] Highlights(JsonElement result, LfLspPositions map, string[] legend, CancellationToken cancellation) =>
        LspEditorPayload.Highlights(result, map, legend, cancellation).ToViewport();

    internal static SourceDiagnostic[] Diagnostics(JsonElement entries, LfLspPositions map) =>
        LspEditorPayload.Diagnostics(entries, map).ToViewport();

    internal static DocumentationSpan? Hover(JsonElement result, LfLspPositions map, string source, int offset) =>
        LspEditorPayload.Hover(result, map, source, offset, "Go").ToViewport();
}
