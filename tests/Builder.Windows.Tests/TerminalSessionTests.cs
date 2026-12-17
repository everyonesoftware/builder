using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Builder.Windows;
using VirtualTerminal;

internal static class TerminalSessionTests
{
    // Run on an STA. The hidden HWND gives the actual WPF terminal a laid-out surface without taking desktop focus.
    internal static void Run(string root)
    {
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var run = RunAsync(root);
            if (!run.IsCompleted)
            {
                var frame = new DispatcherFrame();
                _ = run.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
            }
            run.GetAwaiter().GetResult();
            Console.WriteLine("PASS ConPTY: real PowerShell input, working directory, rendered output, exit and owned child cleanup");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static async Task RunAsync(string root)
    {
        var leaf = $"terminal space {Guid.NewGuid():N}";
        var directory = Directory.CreateDirectory(Path.Combine(root, leaf));
        try
        {
            using var hwnd = new HwndSource(new HwndSourceParameters("Builder terminal check") { Width = 950, Height = 360 });
            var terminal = new TerminalSessionView(directory.FullName);
            hwnd.RootVisual = terminal;
            try
            {
                // Neither marker appears as a contiguous substring of the command echoed by PowerShell.
                // Route WPF text input through the real terminal control, not just the harness send API.
                var renderer = ((Grid)terminal.Content).Children.OfType<TerminalControl>().Single();
                var command = $"if ((Split-Path -Leaf (Get-Location).Path) -eq '{leaf}') {{ Write-Output ('Builder_' + 'cwd_ok') }}";
                var text = new TextComposition(InputManager.Current, renderer, command);
                renderer.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, text)
                    { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
                renderer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, hwnd, Environment.TickCount, Key.Enter)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                await WaitFor(() => HasOutputPixels(renderer, "Builder_cwd_ok"), "PowerShell output did not paint in the WPF surface.");
                terminal.SendInput("Write-Output ('Builder_' + 'last_frame'); exit 23\r");
                if (await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(20)) != 23)
                    throw new InvalidOperationException("PowerShell did not exit with the requested code.");
                if (!terminal.ScreenText.Contains("Builder_last_frame"))
                    throw new InvalidOperationException("Terminal lost the final output frame on shell exit.");
            }
            finally
            {
                terminal.Stop();
                await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            }

            var owned = new TerminalSessionView(directory.FullName);
            var sibling = new TerminalSessionView(directory.FullName);
            hwnd.RootVisual = owned;
            try
            {
                owned.SendInput("$p = Start-Process -FilePath (Join-Path $PSHOME powershell.exe) -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep 120' -NoNewWindow -PassThru; Write-Output ('Child_' + $p.Id)\r");
                const string childMarker = @"Child_([0-9]+)";
                await WaitFor(() => Regex.IsMatch(owned.ScreenText, childMarker), "PowerShell did not create the owned fixture child.");
                using var child = Process.GetProcessById(int.Parse(Regex.Match(owned.ScreenText, childMarker).Groups[1].Value));
                _ = child.Handle; // Hold the exact process identity across Stop.
                owned.Stop();
                owned.Stop();
                if (await owned.Completion.WaitAsync(TimeSpan.FromSeconds(20)) is not null)
                    throw new InvalidOperationException("Expected cancellation when closing the owned terminal.");
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

                hwnd.RootVisual = sibling;
                sibling.SendInput("Write-Output ('Still_' + 'running'); exit 31\r");
                if (await sibling.Completion.WaitAsync(TimeSpan.FromSeconds(20)) != 31 || !sibling.ScreenText.Contains("Still_running"))
                    throw new InvalidOperationException("Closing one terminal interrupted another terminal.");
            }
            finally
            {
                owned.Stop();
                sibling.Stop();
                await Task.WhenAll(owned.Completion, sibling.Completion).WaitAsync(TimeSpan.FromSeconds(20));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool HasOutputPixels(TerminalControl renderer, string marker)
    {
        var lines = renderer.GetVisibleScreenText().Split('\n');
        int row = Array.FindIndex(lines, line => line.TrimEnd() == marker);
        var cell = renderer.CellSize;
        if (row < 0 || cell.Width <= 0 || cell.Height <= 0) return false;
        renderer.UpdateLayout();
        int top = (int)(renderer.Padding.Top + row * cell.Height);
        int width = (int)renderer.ActualWidth, height = (int)renderer.ActualHeight;
        if (width <= 0 || top + cell.Height > height) return false;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(renderer);
        int columns = (int)(marker.Length * cell.Width), rows = (int)cell.Height;
        if (columns + renderer.Padding.Left > width) return false;
        var pixels = new byte[columns * rows * 4];
        bitmap.CopyPixels(new System.Windows.Int32Rect((int)renderer.Padding.Left, top, columns, rows), pixels, columns * 4, 0);
        int painted = 0;
        for (int offset = 0; offset < pixels.Length; offset += 4)
            if (pixels[offset + 1] > 128) painted++;
        return painted > 40;
    }

    private static async Task WaitFor(Func<bool> condition, string failure)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20)) throw new InvalidOperationException(failure);
            await Task.Delay(20);
        }
    }
}
