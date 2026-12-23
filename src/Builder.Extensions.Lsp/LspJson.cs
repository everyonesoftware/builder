using System.Text.Json;

namespace Builder.Extensions.Lsp;

public static class LspJson
{
    public static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    public static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return TryProperty(element, name, out var node) && node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out value);
    }

    public static string? String(JsonElement element, string name) =>
        TryProperty(element, name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;
}
