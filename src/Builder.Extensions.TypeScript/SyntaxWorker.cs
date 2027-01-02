using System.IO;
using System.Text.Json;
using Builder.Extensions.Api;

namespace Builder.Extensions.TypeScript;

// A single bounded request per job-owned process allows hard cancellation inside a native parser.
internal static class SyntaxWorker
{
    private static readonly SemaphoreSlim Slots = new(2);

    internal static async Task<TResult?> AnalyzeAsync<TRequest, TResult>(IExtensionHost host,
        string argument, TRequest request, CancellationToken cancellation)
    {
        await Slots.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var token = deadline.Token;
                token.ThrowIfCancellationRequested();
                using var worker = host.StartWorker(argument);
                using var registration = token.Register(worker.Stop);
                await JsonSerializer.SerializeAsync(worker.Output, request, cancellationToken: token).ConfigureAwait(false);
                await worker.Output.DisposeAsync().ConfigureAwait(false);
                return await JsonSerializer.DeserializeAsync<TResult>(worker.Input, cancellationToken: token).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
        }
        finally { Slots.Release(); }
    }

    internal static async Task<int> RunAsync<TRequest, TResult>(Stream input, Stream output, int maxRequestBytes, Func<TRequest, TResult?> parse)
        where TRequest : class
    {
        // The worker does not start parsing until the parent assigns it to its job and sends input.
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = await input.ReadAsync(buffer).ConfigureAwait(false);
            if (count == 0) break;
            if (bytes.Length + count > maxRequestBytes) return 1;
            bytes.Write(buffer, 0, count);
        }
        if (bytes.Length == 0) return 0;
        try
        {
            bytes.Position = 0;
            var request = await JsonSerializer.DeserializeAsync<TRequest>(bytes).ConfigureAwait(false);
            var result = request is null ? default : parse(request);
            await JsonSerializer.SerializeAsync(output, result).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (error is JsonException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return 1;
        }
    }
}
