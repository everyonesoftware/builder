using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Builder.Windows;

public partial class MainWindow
{
    public static RoutedCommand ToggleTerminalCommand { get; } = new();
    public static RoutedCommand NewTerminalCommand { get; } = new();
    private readonly List<TabItem> terminalTabs = [];
    private TabItem? terminalReturnTab;
    private int nextTerminal;

    private void InitializeTerminal()
    {
        TerminalItem.CommandTarget = TerminalButton.CommandTarget = this;
        CommandBindings.Add(new(ToggleTerminalCommand, (_, _) => ToggleTerminal()));
        CommandBindings.Add(new(NewTerminalCommand, (_, _) => CreateTerminal()));
        // Handle the window shortcut before a terminal renderer can treat it as shell input.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Oem3 || e.KeyboardDevice.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (!e.IsRepeat) ToggleTerminal();
        };
    }

    private void ToggleTerminal()
    {
        if (DocumentTabs.SelectedItem is TabItem selected && terminalTabs.Contains(selected)) HideTerminal();
        else if (terminalTabs.LastOrDefault() is { } last) ShowTerminal(last);
        else CreateTerminal();
    }

    private void CreateTerminal()
    {
        var directory = workspacePath ?? (terminalReturnTab?.Tag is string path ? Path.GetDirectoryName(path) : null)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var session = new TerminalSessionView(directory);
        var number = ++nextTerminal;
        var title = number == 1 ? "Terminal · PowerShell" : $"Terminal · PowerShell {number}";
        var tab = new TabItem { Header = title, HeaderTemplate = (DataTemplate)FindResource("TerminalTabHeader") };
        AutomationProperties.SetName(tab, title);

        var toolbar = new DockPanel { LastChildFill = true, Margin = new Thickness(8, 4, 8, 4) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        toolbar.Children.Add(actions);
        AddAction("+", "New terminal session", (_, _) => CreateTerminal());
        AddAction("■", "End terminal session", (_, _) => RemoveDocumentTab(tab, restoreFocus: true));
        AddAction("−", "Return to editor without ending the session", (_, _) => HideTerminal());
        toolbar.Children.Add(new TextBlock
        {
            Text = "Started in " + directory, ToolTip = directory, Opacity = 0.8,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        });
        var page = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Children.Add(toolbar);
        page.Children.Add(session);
        tab.Content = page;
        terminalViews.Add(tab, session);
        ShowTerminal(tab);

        void AddAction(string glyph, string name, RoutedEventHandler click)
        {
            var button = new Button { Content = glyph, ToolTip = name, MinWidth = 30, Margin = new Thickness(4, 0, 0, 0) };
            AutomationProperties.SetName(button, name);
            button.Click += click;
            actions.Children.Add(button);
        }
    }

    private readonly Dictionary<TabItem, TerminalSessionView> terminalViews = [];

    private void ShowTerminal(TabItem tab)
    {
        ActivateTab(tab);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (tab.IsSelected && terminalViews.TryGetValue(tab, out var view)) view.FocusTerminal();
        }, DispatcherPriority.Input);
    }

    private void HideTerminal()
    {
        var destination = terminalReturnTab is { } previous && DocumentTabs.Items.Contains(previous) ? previous :
            DocumentTabs.Items.OfType<TabItem>().LastOrDefault(tab => !terminalViews.ContainsKey(tab));
        if (destination is null)
        {
            DocumentTabs.SelectedIndex = -1;
            TerminalButton.Focus();
            return;
        }
        ActivateTab(destination);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!destination.IsSelected) return;
            if (destination.Content is FileDocumentView view && view.Viewport.IsVisible) view.Viewport.Focus();
            else destination.Focus();
        }, DispatcherPriority.Input);
    }

    private void TrackTerminalSelection(TabItem? tab)
    {
        if (tab is null) return;
        if (terminalViews.ContainsKey(tab))
        {
            terminalTabs.Remove(tab);
            terminalTabs.Add(tab);
        }
        else terminalReturnTab = tab;
    }

    private void ForgetTerminal(TabItem tab)
    {
        if (terminalReturnTab == tab) terminalReturnTab = null;
        terminalTabs.Remove(tab);
        if (terminalViews.Remove(tab, out var view)) view.Stop();
    }

    private void StopTerminals()
    {
        foreach (var view in terminalViews.Values) view.Stop();
        terminalViews.Clear();
        terminalTabs.Clear();
    }
}