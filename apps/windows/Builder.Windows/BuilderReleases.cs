using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Builder.Windows;

internal static class BuilderReleases
{
    internal const string Repository = "https://github.com/everyonesoftware/builder";
    private const string LatestReleaseApi = "https://api.github.com/repos/everyonesoftware/builder/releases/latest";

    internal static async Task<Version?> GetLatestAsync(HttpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.UserAgent.ParseAdd("Builder");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String &&
                tag.GetString() is { } value && value.StartsWith('v') &&
                Version.TryParse(value[1..], out var version) && version.Build >= 0 && version.Revision < 0)
                return version;
            return null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }
}
