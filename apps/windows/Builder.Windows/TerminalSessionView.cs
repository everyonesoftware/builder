using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using VirtualTerminal;
using VirtualTerminal.Session;

namespace Builder.Windows;

internal sealed class TerminalSessionView : UserControl
{
    private readonly TerminalControl terminal = new()
    {
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 13,
        Padding = new Thickness(8, 4, 8, 4),
        ScreenBackground = Color.FromRgb(24, 24, 24),
        ScreenForeground = Color.FromRgb(229, 229, 229)
    };
    private readonly Border status = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(8),
        Padding = new Thickness(8, 4, 8, 4),
        Background = SystemColors.WindowBrush
    };
    private readonly TextBlock statusText = new() { Foreground = SystemColors.WindowTextBrush };
    private readonly DisplaySession session = new();
    private readonly ConPtyTerminal connection;
    private bool stopped;

    internal TerminalSessionView(string workingDirectory)
    {
        AutomationProperties.SetName(terminal, "PowerShell terminal");
        AutomationProperties.SetLiveSetting(statusText, AutomationLiveSetting.Polite);
        status.Child = statusText;
        var content = new Grid();
        content.Children.Add(terminal);
        content.Children.Add(status);
        Content = content;

        terminal.Session = session;
        // Never let shell output read or overwrite the desktop clipboard with OSC 52.
        ((TerminalDecoder)session.Decoder).Options.AllowClipboard = false;
        connection = new ConPtyTerminal(workingDirectory, session.Receive);
        session.Connection = connection;
        _ = ObserveCompletionAsync();
    }

    internal string ScreenText => terminal.GetVisibleScreenText();
    internal Task<int?> Completion => connection.Completion;
    internal void FocusTerminal() { if (!stopped) terminal.Focus(); }
    internal void SendInput(string text) { if (!stopped) session.Write(Encoding.UTF8.GetBytes(text)); }

    internal void Stop()
    {
        if (stopped) return;
        stopped = true;
        connection.Stop();
        terminal.Session = null;
        terminal.Dispose();
        // Decoder disposal must follow the last read. No waits or native teardown on the dispatcher.
        _ = Completion.ContinueWith(_ => session.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task ObserveCompletionAsync()
    {
        string text;
        try
        {
            var code = await Completion.ConfigureAwait(false);
            text = code is int exit ? $"PowerShell exited ({exit})." : "PowerShell stopped.";
        }
        catch (Exception)
        {
            // Don’t surface raw process/terminal exceptions (they can include private data).
            text = "PowerShell could not start or the terminal stopped unexpectedly.";
        }
        if (Dispatcher.HasShutdownStarted) return;
        try { await Dispatcher.InvokeAsync(() => ShowStatus(text)); }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
    }

    private void ShowStatus(string text)
    {
        if (stopped) return;
        terminal.AllowDirectInput = false;
        terminal.CursorVisible = false;
        statusText.Text = text;
        status.Visibility = Visibility.Visible;
    }

    private sealed class DisplaySession : TerminalSession
    {
        internal ConPtyTerminal? Connection { get; set; }

        internal void Receive(byte[] data, int count)
        {
            Decoder.Write(data.AsSpan(0, count));
            Decoder.Flush();
            NotifyBufferUpdated();
        }

        public override void Write(ReadOnlySpan<byte> data) => Connection?.Write(data);

        public override void Resize(ushort columns, ushort rows, bool pushScrollback = false)
        {
            base.Resize(columns, rows, pushScrollback: false);
            Connection?.Resize(columns, rows);
        }

        protected override void Dispose(bool disposing) { }
    }
}
