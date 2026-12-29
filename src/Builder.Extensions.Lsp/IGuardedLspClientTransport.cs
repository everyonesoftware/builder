using System.Text.Json;

namespace Builder.Extensions.Lsp;

/// <summary>
/// A transport that asks permission at the moment each frame is written. <c>dispatch</c> either calls
/// the write it is given and returns its result, or returns null to drop the frame.
/// </summary>
public interface IGuardedLspClientTransport : ILspClientTransport
{
    /// <summary>Returns false if the frame was dropped.</summary>
    Task<bool> TryNotifyAsync(string method, object parameters, Func<Func<ValueTask>, ValueTask?> dispatch);

    /// <summary>Returns null if the frame was dropped, otherwise the pending reply.</summary>
    Task<Task<JsonElement>?> TryBeginRequestAsync(string method, object parameters, CancellationToken cancellation,
        Func<Func<ValueTask>, ValueTask?> dispatch);
}
