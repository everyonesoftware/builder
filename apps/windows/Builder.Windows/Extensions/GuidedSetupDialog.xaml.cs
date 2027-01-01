using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Builder.Extensions.Api;
using Builder.Extensions.Lsp;
using Microsoft.Win32;

namespace Builder.Windows;

// Draws a tool's setup from what the tool says it found and what it can do about it.
internal partial class GuidedSetupDialog : Window
{
    private readonly IGuidedServerTool tool;
    private readonly string settings;
    private readonly Action ready;
    private readonly Action changed;
    private GuidedSetupStep? next;
    private bool busy;

    /// <param name="ready">Called whenever everything the tool needs is found.</param>
    /// <param name="changed">Called when the user points at another program.</param>
    internal GuidedSetupDialog(string language, IGuidedServerTool tool, string settings, Action ready,
        Action changed)
    {
        this.tool = tool;
        this.settings = settings;
        this.ready = ready;
        this.changed = changed;
        InitializeComponent();
        Title = Heading.Text = $"Set Up {language}";
        Browse.Content = tool.Existing?.Action;
        Browse.Visibility = tool.Existing is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshTools();
    }

    internal IReadOnlyList<ToolComponent> Found { get; private set; } = [];

    internal void RefreshTools()
    {
        var state = tool.Inspect(settings);
        Found = state.Components;
        next = state.Next;
        Components.Children.Clear();
        Components.RowDefinitions.Clear();
        foreach (var component in Found)
        {
            var row = Components.RowDefinitions.Count;
            Components.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var name = new TextBlock
                { Text = component.Name, FontWeight = FontWeights.SemiBold, Margin = new(0, 2, 0, 2) };
            var path = new TextBlock
            {
                Text = component.Path ?? component.Missing, ToolTip = component.Path,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 2, 0, 2),
            };
            Grid.SetRow(name, row);
            Grid.SetRow(path, row);
            Grid.SetColumn(path, 1);
            Components.Children.Add(name);
            Components.Children.Add(path);
        }
        Summary.Text = state.Summary;
        Next.Content = next?.Action;
        Next.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        if (next is null) ready();
    }

    private void BrowseClick(object sender, RoutedEventArgs e) => ChooseExisting();

    internal void ChooseExisting()
    {
        if (tool.Existing is not { } existing) return;
        var picker = new OpenFileDialog
            { Title = existing.PickerTitle, Filter = existing.Filter, CheckFileExists = true };
        if (picker.ShowDialog(this) == true) Use(picker.FileName);
    }

    internal void Use(string path)
    {
        try { tool.UseExisting(settings, path); }
        catch (ExtensionRejectedException error)
        {
            ShowFailure(error.Message);
            return;
        }
        Failure.Visibility = Visibility.Collapsed;
        changed();
        RefreshTools();
    }

    private async void NextClick(object sender, RoutedEventArgs e)
    {
        if (busy || next is not { } step) return;
        if (MessageBox.Show(this, step.Question, step.Title, MessageBoxButton.YesNo,
            step.Warn ? MessageBoxImage.Warning : MessageBoxImage.Question,
            MessageBoxResult.No) != MessageBoxResult.Yes) return;

        SetBusy(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        try
        {
            await step.Run(text => Summary.Text = text, timeout.Token);
            RefreshTools();
            if (next?.Action == step.Action) ShowFailure(step.Undetected);
        }
        catch (Exception error) when (MainWindow.ServerError(error))
        {
            RefreshTools();
            ShowFailure(step.Failure);
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        Next.IsEnabled = Browse.IsEnabled = CloseSetup.IsEnabled = !value;
        Progress.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        if (value) Failure.Visibility = Visibility.Collapsed;
    }

    private void ShowFailure(string message)
    {
        Failure.Text = message;
        Failure.Visibility = Visibility.Visible;
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (busy) e.Cancel = true;
        base.OnClosing(e);
    }
}
