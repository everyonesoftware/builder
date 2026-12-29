using System.IO;
using Builder.Extensions.Api;

namespace Builder.Windows.Extensions;

// Every check runs under the launch lock and, when given, the durable policy file lock, so revoking
// approval can't race a process launch or a frame being written.
internal sealed class ExtensionGrant(Func<bool> canStart, object launchLock, Func<bool>? canUse = null,
    Func<IDisposable>? lockDurablePolicy = null) : IExtensionGrant
{
    public bool IsGranted => (canUse ?? canStart)();

    public bool TryStart(Action start)
    {
        lock (launchLock)
        {
            using var policy = lockDurablePolicy?.Invoke();
            if (!canStart()) return false;
            start();
            return true;
        }
    }

    public bool TryUse(Action use)
    {
        lock (launchLock)
        {
            IDisposable? policy;
            try { policy = lockDurablePolicy?.Invoke(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
            using (policy)
            {
                if (!IsGranted) return false;
                use();
                return true;
            }
        }
    }
}
