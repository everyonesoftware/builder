using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Builder.Windows;

// The button beside a document's line count, naming the extensions that handle that document.
public partial class MainWindow
{
    private const string PlainText = "Plain text";

    private WorkspaceLanguageInfo[] LanguagesFor(string? path) => path is null ? [] :
        workspaceLanguages.Where(language => language.Language switch
        {
            var id when id == projectLanguage => projectExtension.Supports(path),
            _ => SnapshotLanguageNamed(language.Language) is { } snapshot
                ? snapshot.Extension.Supports(path) : language.Matches(path)
        }).ToArray();

    private string? LanguageProblem(WorkspaceLanguageInfo language, string path) =>
        !ExtensionEnabled(language.Language) ? "disabled" :
        !WorkspaceAllows(language.Language, path) ? "off for this folder" : null;

    private void RefreshLanguageButtons()
    {
        foreach (var tab in DocumentTabs.Items.OfType<TabItem>())
            if (tab.Content is FileDocumentView view) RefreshLanguageButton(tab, view);
    }

    private void RefreshLanguageButton(TabItem tab, FileDocumentView view)
    {
        var path = tab.Tag as string;
        var names = LanguagesFor(path).Select(language =>
            LanguageProblem(language, path!) is null ? language.Name : language.Name + " (off)");
        view.SetLanguage(string.Join(", ", names) is { Length: > 0 } text ? text : PlainText, () => ShowLanguageMenu(tab, view));
    }

    private void ShowLanguageMenu(TabItem tab, FileDocumentView view)
    {
        var path = tab.Tag as string;
        var menu = new ContextMenu { PlacementTarget = view.LanguageSelector, Placement = PlacementMode.Top };
        var languages = LanguagesFor(path);
        foreach (var language in languages)
            menu.Items.Add(new MenuItem { Header = LanguageProblem(language, path!) is { } problem ? $"{language.Name} — {problem}" : language.Name,
                IsChecked = LanguageProblem(language, path!) is null, IsEnabled = false });
        if (languages.Length == 0)
            menu.Items.Add(new MenuItem { Header = path is null ? "Save the file to choose an extension" : "No extension handles this file", IsEnabled = false });
        menu.Items.Add(new Separator());
        var folder = new MenuItem { Header = "Folder extensions…" };
        folder.Click += (_, _) => { if (!WorkspaceExtensionFlyoutOpen) ToggleWorkspaceExtensionPopup(this, new()); };
        menu.Items.Add(folder);
        var settings = new MenuItem { Header = "Extension settings…" };
        settings.Click += (_, _) => ExtensionsItem.RaiseEvent(new(MenuItem.ClickEvent, ExtensionsItem));
        menu.Items.Add(settings);
        view.LanguageSelector.ContextMenu = menu;
        menu.IsOpen = true;
    }
}
