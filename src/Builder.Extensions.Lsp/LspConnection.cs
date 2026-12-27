using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Builder.Extensions.Lsp;

/// <summary>Reads and writes LSP frames on caller-owned streams. Use one read loop; writes are serialized.</summary>
public sealed class LspConnection(Stream input, Stream output)
{
    private const int MaxHeaderLength = 8 * 1024;
    private const int MaxContentLength = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly byte[] readBuffer = new byte[8 * 1024];
    private readonly byte[] header = new byte[MaxHeaderLength];
    private readonly SemaphoreSlim writeLock = new(1);
    private int readStart;
    private int readEnd;

    public async Task<JsonElement?> ReadAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var headerLength = 0;
        while (headerLength < MaxHeaderLength)
        {
            if (readStart == readEnd)
            {
                readEnd = await input.ReadAsync(readBuffer.AsMemory(), cancellation).ConfigureAwait(false);
                readStart = 0;
                if (readEnd == 0)
                {
                    if (headerLength == 0)
                        return null;
                    throw new EndOfStreamException("Incomplete LSP header.");
                }
            }

            header[headerLength++] = readBuffer[readStart++];
            if (headerLength >= 4 && header.AsSpan(headerLength - 4, 4).SequenceEqual("\r\n\r\n"u8))
            {
                var length = ParseContentLength(header.AsSpan(0, headerLength - 4));
                var body = GC.AllocateUninitializedArray<byte>(length);
                var buffered = Math.Min(length, readEnd - readStart);
                readBuffer.AsSpan(readStart, buffered).CopyTo(body);
                readStart += buffered;
                await input.ReadExactlyAsync(body.AsMemory(buffered), cancellation).ConfigureAwait(false);
                return JsonSerializer.Deserialize<JsonElement>(body);
            }
        }
        throw new InvalidDataException("LSP header exceeds the size limit.");
    }

    public async Task WriteAsync<T>(T message, CancellationToken cancellation = default)
    {
        await writeLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            if (body.Length > MaxContentLength)
                throw new InvalidDataException("LSP payload exceeds the size limit.");
            var prefix = Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {body.Length}\r\n\r\n"));
            await output.WriteAsync(prefix.AsMemory(), cancellation).ConfigureAwait(false);
            await output.WriteAsync(body.AsMemory(), cancellation).ConfigureAwait(false);
            await output.FlushAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    // Dispatch must either start the write synchronously and return its completion, or decline it.
    // No part of the frame is written before dispatch, and async completion never holds caller policy locks.
    public async Task<bool> TryWriteAsync<T>(T message, Func<Func<ValueTask>, ValueTask?> dispatch, CancellationToken cancellation)
    {
        await writeLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            if (body.Length > MaxContentLength)
                throw new InvalidDataException("LSP payload exceeds the size limit.");
            var prefix = Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {body.Length}\r\n\r\n"));
            var frame = GC.AllocateUninitializedArray<byte>(prefix.Length + body.Length);
            prefix.CopyTo(frame, 0);
            body.CopyTo(frame, prefix.Length);
            cancellation.ThrowIfCancellationRequested();
            if (dispatch(() => output.WriteAsync(frame.AsMemory(), cancellation)) is not { } write) return false;
            await write.ConfigureAwait(false);
            await output.FlushAsync(cancellation).ConfigureAwait(false);
            return true;
        }
        finally { writeLock.Release(); }
    }

    private static int ParseContentLength(ReadOnlySpan<byte> header)
    {
        var length = 0;
        foreach (var field in Encoding.ASCII.GetString(header).Split("\r\n", StringSplitOptions.None))
        {
            var colon = field.IndexOf(':');
            if (colon <= 0)
                throw new InvalidDataException("Malformed LSP header field.");
            if (!field.AsSpan(0, colon).Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (length != 0 || !int.TryParse(field.AsSpan(colon + 1).Trim(" \t"), NumberStyles.None, CultureInfo.InvariantCulture, out length)
                            || length <= 0 || length > MaxContentLength)
                throw new InvalidDataException("Invalid LSP Content-Length.");
        }
        return length != 0 ? length : throw new InvalidDataException("Missing LSP Content-Length.");
    }
}
