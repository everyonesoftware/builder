using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;

namespace Builder.Windows;

internal partial class ExplorerActionDialog : Window
{
    private readonly Func<string, Task> apply;
    private readonly bool create;
    private bool working;

    internal ExplorerActionDialog(string title, string description, string path, string action, bool create, Func<string, Task> apply)
    {
        InitializeComponent();
        this.apply = apply;
        this.create = create;
        Title = Heading.Text = title;
        Description.Text = description;
        TargetPath.Text = path;
        TargetPath.ToolTip = path;
        CommitAction.Content = action;
        CommitAction.IsDefault = create;
        if (create)
        {
            NameForm.Visibility = Visibility.Visible;
            Loaded += (_, _) => ItemName.Focus();
        }
    }

    private async void CommitActionClick(object sender, RoutedEventArgs e)
    {
        if (await TrySubmitAsync()) DialogResult = true;
    }

    internal async Task<bool> TrySubmitAsync()
    {
        if (working) return false;
        working = true;
        ActionError.Visibility = Visibility.Collapsed;
        CommitAction.IsEnabled = CancelAction.IsEnabled = ItemName.IsEnabled = false;
        try
        {
            await apply(ItemName.Text);
            return true;
        }
        catch (Exception error) when (MainWindow.IsFileError(error))
        {
            ActionError.Text = error.Message;
            ActionError.Visibility = Visibility.Visible;
            UIElementAutomationPeer.CreatePeerForElement(ActionError)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            return false;
        }
        finally
        {
            working = false;
            CommitAction.IsEnabled = CancelAction.IsEnabled = ItemName.IsEnabled = true;
            if (create && ActionError.Visibility == Visibility.Visible) ItemName.Focus();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (working) e.Cancel = true;
        base.OnClosing(e);
    }
}