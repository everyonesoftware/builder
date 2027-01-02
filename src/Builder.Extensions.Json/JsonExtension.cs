using System.Text;
using System.Text.Json;
using Builder.Extensions.Api;

namespace Builder.Extensions.Json;

public sealed class JsonExtension : IDocumentExtension
{
    public const string Worker = "--builtin-json-lsp";

    public string Id => "Json";
    public string Name => "JSON";
    public string Summary => "Syntax highlighting and line-by-line diagnostics.";
    public string? WorkerArgument => Worker;
    public int DefaultIndentWidth => 2;

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#20323C"),
        new("M20 11 H18 C15 11 14 12.5 14 15 V19 C14 21.9 12.6 24 10 24 C12.6 24 14 26.1 14 29 V33 C14 35.5 15 37 18 37 H20",
            Stroke: "#92E2D2", StrokeWidth: 3.5),
        new("M28 11 H30 C33 11 34 12.5 34 15 V19 C34 21.9 35.4 24 38 24 C35.4 24 34 26.1 34 29 V33 C34 35.5 33 37 30 37 H28",
            Stroke: "#C6F4E9", StrokeWidth: 3.5),
    ]);

    public bool Supports(string filePath) => Path.GetExtension(filePath).Equals(".json", StringComparison.OrdinalIgnoreCase);

    public bool OpensIndentedBlock(string textBeforeCaret)
    {
        if (textBeforeCaret is not [.., '{' or '[']) return false;
        try
        {
            var utf8 = Encoding.UTF8.GetBytes(textBeforeCaret);
            var reader = new Utf8JsonReader(utf8, isFinalBlock: false, state: default);
            while (reader.Read())
                if (reader.BytesConsumed == utf8.Length &&
                    reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    return true;
        }
        catch (JsonException) { } // A malformed prefix is not enough to identify a scope.
        return false;
    }

    public Task<int> RunWorkerAsync(Stream input, Stream output) => JsonLanguageServer.RunAsync(input, output);

    public IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host) => new JsonExtensionClient(host.StartWorker(Worker));
}
