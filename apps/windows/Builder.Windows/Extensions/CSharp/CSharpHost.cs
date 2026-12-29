using System.IO;
using Builder.Extensions.CSharp;

namespace Builder.Windows.Extensions;

// Supplies the C# extension with what only the Windows app can: the approved folder, the user's
// permission and a contained process.
internal static class CSharpHost
{
    internal static CSharpLanguageServer Create(string executable, string root, MsBuildLocalFile.Identity identity,
        Func<bool> canStart, object launchLock, Func<bool>? canUse = null, Func<IDisposable>? lockDurablePolicy = null,
        Func<Stream, Stream>? wrapOutput = null) =>
        new(LocalExtensionWorkspace.RequireLocal(executable), new LocalExtensionWorkspace(root, identity),
            new ExtensionGrant(canStart, launchLock, canUse, lockDurablePolicy),
            (start, notification, request) => new WindowsLspTransport(start, notification, request,
                guardedDispatch: true, wrapOutput));
}
