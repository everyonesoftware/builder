using System.Text.Json;

namespace Builder.Extensions.Lsp;

public interface ILspClientTransport
{
    int ProcessId { get; }
    bool IsStopped { get; }
    Task Completion { get; }
    void Stop();
    Task NotifyAsync(string method, object parameters);
    Task<Task<JsonElement>> BeginRequestAsync(string method, object parameters, CancellationToken cancellation);
}
