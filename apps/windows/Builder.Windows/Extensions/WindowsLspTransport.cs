using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Builder.Extensions.Lsp;
using static Builder.Extensions.Lsp.LspJson;

namespace Builder.Windows.Extensions;

internal sealed class WindowsLspTransport : IGuardedLspClientTransport
{
    private readonly ExtensionProcess process;
    private readonly LspConnection wire;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly Action<string, JsonElement> notification;
    private readonly Func<string, JsonElement, (bool Supported, object? Result)> clientRequest;
    private int lastId;

    internal WindowsLspTransport(ProcessStartInfo start, Action<string, JsonElement> notification,
        Func<string, JsonElement, (bool Supported, object? Result)> clientRequest, bool guardedDispatch = false,
        Func<Stream, Stream>? wrapOutput = null, bool singleProcess = false)
    {
        process = new(start, overlappedInput: guardedDispatch, singleProcess: singleProcess);
        try { wire = new(process.Input, wrapOutput?.Invoke(process.Output) ?? process.Output); }
        catch { process.Dispose(); throw; }
        this.guardedDispatch = guardedDispatch;
        this.notification = notification;
        this.clientRequest = clientRequest;
        Completion = Task.Run(PumpAsync);
    }

    private readonly bool guardedDispatch;

    public int ProcessId => process.ProcessId;
    public bool IsStopped => stopped.IsCancellationRequested;
    public Task Completion { get; }

    public void Stop()
    {
        process.Stop();
        stopped.Cancel();
    }

    public Task NotifyAsync(string method, object parameters) =>
        SendAsync(new { jsonrpc = "2.0", method, @params = parameters });

    public Task<bool> TryNotifyAsync(string method, object parameters, Func<Func<ValueTask>, ValueTask?> dispatch) =>
        SendAsync(new { jsonrpc = "2.0", method, @params = parameters }, dispatch);

    // Finish the write before the caller releases its document-order gate, but let
    // other requests/overlays proceed while waiting for this request's reply.
    public async Task<Task<JsonElement>> BeginRequestAsync(string method, object parameters, CancellationToken cancellation) =>
        (await BeginRequestCoreAsync(method, parameters, cancellation, null).ConfigureAwait(false))!;

    public Task<Task<JsonElement>?> TryBeginRequestAsync(string method, object parameters, CancellationToken cancellation,
        Func<Func<ValueTask>, ValueTask?> dispatch) => BeginRequestCoreAsync(method, parameters, cancellation, dispatch);

    private async Task<Task<JsonElement>?> BeginRequestCoreAsync(string method, object parameters, CancellationToken cancellation,
        Func<Func<ValueTask>, ValueTask?>? dispatch)
    {
        cancellation.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref lastId);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, response)) throw new IOException("language server request ID conflict.");
        try
        {
            if (!await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, dispatch).ConfigureAwait(false))
            {
                pending.TryRemove(id, out _);
                return null;
            }
        }
        catch { pending.TryRemove(id, out _); throw; }
        return AwaitResponseAsync();

        async Task<JsonElement> AwaitResponseAsync()
        {
            try { return await response.Task.WaitAsync(cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (pending.TryRemove(id, out _) && !IsStopped) _ = CancelAsync(id);
                throw;
            }
            finally { pending.TryRemove(id, out _); }
        }
    }

    private async Task CancelAsync(int id)
    {
        try { await NotifyAsync("$/cancelRequest", new { id }).ConfigureAwait(false); }
        catch (IOException) { }
    }

    private async Task<bool> SendAsync<T>(T message, Func<Func<ValueTask>, ValueTask?>? dispatch = null)
    {
        if (dispatch is not null && !guardedDispatch)
            throw new InvalidOperationException("Guarded dispatch requires overlapped standard input.");
        // Caller cancellation must never interrupt a frame halfway through the pipe.
        // If the transport itself times out or is damaged, retire the whole process.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        // Anonymous redirected pipes can still be in a blocking Windows write after cancellation.
        // Close the job on the deadline as well so there is no child left holding the read end.
        using var unblock = deadline.Token.UnsafeRegister(static state => ((ExtensionProcess)state!).Stop(), process);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (dispatch is not null) return await wire.TryWriteAsync(message, dispatch, deadline.Token).ConfigureAwait(false);
            await wire.WriteAsync(message, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            Stop();
            throw new IOException("The language server connection is unavailable.");
        }
    }

    private async Task PumpAsync()
    {
        var stderr = process.Error is { } stream ? stream.CopyToAsync(Stream.Null, stopped.Token) : Task.CompletedTask;
        try
        {
            while (await wire.ReadAsync(stopped.Token).ConfigureAwait(false) is { ValueKind: JsonValueKind.Object } message)
            {
                if (String(message, "method") is { } method)
                {
                    TryProperty(message, "params", out var parameters);
                    if (!TryProperty(message, "id", out var id)) notification(method, parameters);
                    else
                    {
                        var (supported, result) = clientRequest(method, parameters);
                        if (supported) await SendAsync(new { jsonrpc = "2.0", id, result }).ConfigureAwait(false);
                        else await SendAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Unsupported client request" } }).ConfigureAwait(false);
                    }
                }
                else if (TryInt(message, "id", out var id) && pending.TryRemove(id, out var response))
                {
                    // Server request errors (including no package/content modified) must not kill the session.
                    TryProperty(message, "result", out var result);
                    response.TrySetResult(result);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidOperationException) { }
        finally
        {
            Stop();
            foreach (var id in pending.Keys)
                if (pending.TryRemove(id, out var response)) response.TrySetResult(default);
            // Killing the job closes all write ends. Drain stderr without retaining potentially private logs.
            try { await stderr.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            // Closing the job and pipes doesn't wait for Windows to finish releasing loaded DLLs.
            process.WaitForExitAfterStop();
            process.Dispose();
        }
    }
}
