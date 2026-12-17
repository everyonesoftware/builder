using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    public static RoutedCommand NewTerminalCommand { get; } = new();
    private static readonly DependencyPropertyKey ShowNewTerminalButtonPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ShowNewTerminalButton), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty ShowNewTerminalButtonProperty = ShowNewTerminalButtonPropertyKey.DependencyProperty;
    public bool ShowNewTerminalButton => (bool)GetValue(ShowNewTerminalButtonProperty);

    private int nextTerminal;

    private void InitializeTerminal()
    {
        TerminalItem.CommandTarget = this;
        CommandBindings.Add(new(NewTerminalCommand, (_, _) => CreateTerminal()));
        // Handle creation before the terminal renderer can consume these keys as shell input.
        var shortcuts = InputBindings.OfType<KeyBinding>()
            .Where(binding => binding.Command == NewTerminalCommand || binding.Command == NewSearchTabCommand).ToArray();
        PreviewKeyDown += (_, e) =>
        {
            foreach (var shortcut in shortcuts)
            {
                if (!shortcut.Gesture.Matches(this, e)) continue;
                e.Handled = true;
                if (!e.IsRepeat && shortcut.Command is RoutedCommand command) command.Execute(null, this);
                break;
            }
        };
    }

    private void CreateTerminal()
    {
        var directory = workspacePath ?? (lastFileTab?.Tag is string path ? Path.GetDirectoryName(path) : null)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var session = new TerminalSessionView(directory);
        var number = ++nextTerminal;
        var title = number == 1 ? "Terminal · PowerShell" : $"Terminal · PowerShell {number}";
        var tab = new TabItem
        {
            Header = title, HeaderTemplate = (DataTemplate)FindResource("TerminalTabHeader"), Content = session,
        };
        AutomationProperties.SetName(tab, title);
        ActivateTab(tab);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected) session.FocusTerminal();
        }, DispatcherPriority.Input);
    }

    private void StopTerminals()
    {
        foreach (var tab in DocumentTabs.Items.OfType<TabItem>())
            if (tab.Content is TerminalSessionView terminal) terminal.Stop();
    }
}