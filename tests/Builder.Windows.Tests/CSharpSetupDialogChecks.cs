using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Builder.Windows;

internal static class CSharpSetupDialogChecks
{
    internal static void Run()
    {
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            VerifyExplicitInstall();
            VerifyCloseCancelsInstall();
            VerifyFailureKeepsRetryAvailable();
            Console.WriteLine("PASS C# setup explicit Install, pending UI, ready callback, cancellation and retry");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static void VerifyExplicitInstall()
    {
        var root = Directory.CreateTempSubdirectory("builder-csharp-dialog-");
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = Path.Combine(root.FullName, "Microsoft.CodeAnalysis.LanguageServer.exe");
        int installs = 0, repairs = 0, suspended = 0;
        var callbacks = new List<string>();
        var dialog = new ToolSetupDialog(ToolSetup.For(BuiltInExtensions.ProjectServer.Tool, "C#",
            root.FullName), callbacks.Add, _ =>
        {
            installs++;
            return ready.Task;
        }, _ =>
        {
            Require(suspended == 1, "Reinstall must retire the existing session before downloading its replacement.");
            repairs++;
            return Task.FromResult(path);
        }, () => suspended++);
        try
        {
            Require(installs == 0 && callbacks.Count == 0, "Opening setup must not install or report tools ready.");
            Invoke(dialog.Install);
            Require(installs == 1 && callbacks.Count == 0 && !dialog.Install.IsEnabled,
                "The explicit Install click must enter a busy state without reporting readiness.");
            ready.SetResult(path);
            PumpUntil(() => callbacks.Count == 1);
            Require(callbacks.SequenceEqual([path]) && dialog.Install.Visibility == Visibility.Collapsed,
                "Successful setup must report the exact executable once and hide Install.");
            Require(dialog.Reinstall.Visibility == Visibility.Visible && repairs == 0, "Reinstall must be available but not automatic.");
            Invoke(dialog.Reinstall);
            Require(installs == 1 && repairs == 1 && callbacks.SequenceEqual([path, path]), "Reinstall must use the separate fresh-download path.");
        }
        finally
        {
            ready.TrySetCanceled();
            dialog.Close();
            root.Delete(recursive: true);
        }
    }

    private static void VerifyCloseCancelsInstall()
    {
        var root = Directory.CreateTempSubdirectory("builder-csharp-dialog-");
        // Deliberately allow inline continuation when WPF's Closing handler cancels.
        var pending = new TaskCompletionSource<string>();
        CancellationToken token = default;
        CancellationTokenRegistration registration = default;
        int callbacks = 0, closed = 0;
        var dialog = new ToolSetupDialog(ToolSetup.For(BuiltInExtensions.ProjectServer.Tool, "C#",
            root.FullName), _ => callbacks++, captured =>
        {
            token = captured;
            registration = captured.Register(() => pending.TrySetCanceled(captured));
            return pending.Task;
        });
        dialog.Closed += (_, _) => closed++;
        try
        {
            Invoke(dialog.Install);
            dialog.Close();
            PumpUntil(() => closed > 0);
            Require(token.IsCancellationRequested && callbacks == 0 && closed == 1, "Closing setup must cancel installation without reporting readiness.");
        }
        finally
        {
            registration.Dispose();
            root.Delete(recursive: true);
        }
    }

    private static void VerifyFailureKeepsRetryAvailable()
    {
        var root = Directory.CreateTempSubdirectory("builder-csharp-dialog-");
        var path = Path.Combine(root.FullName, "Microsoft.CodeAnalysis.LanguageServer.exe");
        int calls = 0;
        var callbacks = new List<string>();
        var dialog = new ToolSetupDialog(ToolSetup.For(BuiltInExtensions.ProjectServer.Tool, "C#",
            root.FullName), callbacks.Add, _ => ++calls == 1
            ? Task.FromException<string>(new InvalidDataException("fixture verification failure"))
            : Task.FromResult(path));
        try
        {
            Invoke(dialog.Install);
            Require(dialog.Install.IsEnabled && callbacks.Count == 0 && dialog.Status.Text.Contains("could not be verified", StringComparison.Ordinal),
                "Verification failure must be explained inline and leave Install available.");
            Invoke(dialog.Install);
            Require(calls == 2 && callbacks.SequenceEqual([path]), "Retry must report only successful installation.");
        }
        finally
        {
            dialog.Close();
            root.Delete(recursive: true);
        }
    }

    private static void Invoke(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Require(condition(), "C# setup did not reach the expected state.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
