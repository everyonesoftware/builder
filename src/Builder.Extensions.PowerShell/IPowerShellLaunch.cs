using System.Text.Json;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.PowerShell;

// A host-prepared launch owns verified resources until the transport has stopped.
internal interface IPowerShellLaunch : IDisposable
{
    ILspClientTransport Start(Action<string, JsonElement> notification,
        Func<string, JsonElement, (bool Supported, object? Result)> clientRequest);
}
