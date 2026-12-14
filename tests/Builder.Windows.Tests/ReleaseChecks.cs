using System.Net;
using System.Net.Http;
using Builder.Windows;

internal static class ReleaseChecks
{
    internal static void Run()
    {
        Check(HttpStatusCode.OK, """{"tag_name":"v0.1.25"}""", new Version(0, 1, 25));
        Check(HttpStatusCode.NotFound, """{"message":"Not Found"}""", null);
        Check(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""", null);
        Check(HttpStatusCode.OK, """{"tag_name":"v0.1.25-beta"}""", null);
        Check(HttpStatusCode.OK, """{"tag_name":25}""", null);
        Check(HttpStatusCode.OK, "not JSON", null);
        Console.WriteLine("PASS GitHub release response parsing and unavailable states");
    }

    private static void Check(HttpStatusCode status, string body, Version? expected)
    {
        using var client = new HttpClient(new FixtureResponse(status, body));
        var actual = BuilderReleases.GetLatestAsync(client, CancellationToken.None).GetAwaiter().GetResult();
        if (actual != expected) throw new InvalidOperationException($"Expected release {expected} for {status}/{body}, got {actual}.");
    }

    private sealed class FixtureResponse(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get ||
                request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/everyonesoftware/builder/releases/latest" ||
                request.Headers.Authorization is not null || !request.Headers.UserAgent.Any())
                throw new InvalidOperationException("Expected an anonymous GitHub latest-release request with a user agent.");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
