using Builder.Extensions.Api;

namespace Builder.Extensions.Json;

/// <summary>Talks to one JSON worker, one document at a time.</summary>
public sealed class JsonExtensionClient : IAsyncSourceAnalysisExtension, IDisposable
{
    private readonly IExtensionWorker worker;
    private readonly SemaphoreSlim gate = new(1);
    private readonly JsonSourceAnalysisExtension extension;
    private volatile bool disposed;

    public JsonExtensionClient(IExtensionWorker worker)
    {
        this.worker = worker;
        extension = new(worker.Input, worker.Output);
    }

    public int ProcessId => worker.ProcessId;

    public Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            await gate.WaitAsync(cancellation);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (disposed) throw new IOException("The JSON extension stopped.");
                // Finish the in-flight wire transaction even when its tab no longer needs the result.
                // A timeout kills the child to unblock redirected Windows pipes.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var abort = deadline.Token.Register(worker.Stop);
                var analysis = await extension.AnalyzeAsync(document, deadline.Token);
                cancellation.ThrowIfCancellationRequested();
                return analysis;
            }
            finally { gate.Release(); }
        }, cancellation);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        worker.Stop();
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try { worker.Dispose(); }
            finally { gate.Release(); }
        });
    }
}
