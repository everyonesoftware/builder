using System.IO;
using System.Text.Json;

namespace Builder.Windows.Extensions;

internal static class PowerShellWorker
{
    internal const string Argument = "--powershell-analysis";
    private static readonly SemaphoreSlim Slots = new(2);

    internal static async Task<PowerShellAnalysis?> AnalyzeAsync(string source, CancellationToken cancellation)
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
                using var worker = new ExtensionProcess(Argument);
                using var registration = token.Register(worker.Stop);
                await JsonSerializer.SerializeAsync(worker.Output, source, cancellationToken: token).ConfigureAwait(false);
                await worker.Output.DisposeAsync().ConfigureAwait(false);
                return await JsonSerializer.DeserializeAsync<PowerShellAnalysis>(worker.Input, cancellationToken: token).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
        }
        finally { Slots.Release(); }
    }

    internal static async Task<int> RunAsync(Stream input, Stream output)
    {
        // The worker waits for the parent to assign it to its job before the parent writes input.
        // A single bounded request per process allows hard cancellation even inside the native parser.
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = await input.ReadAsync(buffer).ConfigureAwait(false);
            if (count == 0) break;
            if (bytes.Length + count > PowerShellAnalysis.MaxSourceLength * 6 + 2) return 1;
            bytes.Write(buffer, 0, count);
        }
        if (bytes.Length == 0) return 0;
        try
        {
            bytes.Position = 0;
            var source = await JsonSerializer.DeserializeAsync<string>(bytes).ConfigureAwait(false);
            var result = source is null ? null : PowerShellAnalysis.Parse(source);
            await JsonSerializer.SerializeAsync(output, result).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (error is JsonException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return 1;
        }
    }
}
