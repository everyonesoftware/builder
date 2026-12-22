using System.IO;
using Builder.Extensions.Api;
using Builder.Extensions.Json;

namespace Builder.Windows.Extensions;

internal sealed class JsonExtensionClient : IAsyncSourceAnalysisExtension, IDisposable
{
    internal const string WorkerArgument = "--builtin-json-lsp";
    private readonly ExtensionProcess process = new(WorkerArgument);
    private readonly SemaphoreSlim gate = new(1);
    private readonly IAsyncSourceAnalysisExtension extension;
    private volatile bool disposed;

    internal JsonExtensionClient() => extension = new JsonSourceAnalysisExtension(process.Input, process.Output);
    internal int ProcessId => process.Id;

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
                using var abort = deadline.Token.Register(process.Stop);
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
        process.Stop();
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try { process.Dispose(); }
            finally { gate.Release(); }
        });
    }
}
