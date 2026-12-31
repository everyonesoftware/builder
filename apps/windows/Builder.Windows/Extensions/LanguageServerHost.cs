using System.IO;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Builder.Extensions.Lsp;

namespace Builder.Windows.Extensions;

// Supplies a language server extension with what only the Windows app can: the approved folder, the
// user's permission and a contained process.
internal static class LanguageServerHost
{
    internal static ILanguageServer Create(ILanguageServerExtension extension, string executable, string root,
        LocalFile.Identity identity, Func<bool> canStart, object launchLock, Func<bool>? canUse = null,
        Func<IDisposable>? lockDurablePolicy = null, Func<Stream, Stream>? wrapOutput = null) =>
        extension.CreateServer(LocalExtensionWorkspace.RequireLocal(executable), new LocalExtensionWorkspace(root, identity),
            new ExtensionGrant(canStart, launchLock, canUse, lockDurablePolicy),
            (start, notification, request) => new WindowsLspTransport(start, notification, request,
                guardedDispatch: true, wrapOutput));
}
