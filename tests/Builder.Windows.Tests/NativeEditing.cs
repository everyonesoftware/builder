using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using Builder.Windows;

internal static class NativeEditing
{
    internal static void Host(string settings, string source)
    {
        var thread = new Thread(() =>
        {
            var app = new Application();
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/Builder;component/Scrollbars.xaml", UriKind.Relative)
            });
            var window = new MainWindow(settings);
            window.Loaded += (_, _) => window.OpenStartupPath(source);
            app.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    internal static void Check(string root)
    {
        var path = Path.Combine(root, "native-editing.txt");
        var encoding = Encoding.BigEndianUnicode;
        const string source = "abc\r\nsecond 🌱\r\n";
        const string saved = "c\r\nsecond 🌱\r\n";
        const string draft = "\r\nsecond 🌱\r\n";
        File.WriteAllText(path, source, encoding);
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Builder.Windows.Tests.exe")) { UseShellExecute = false };
        foreach (var arg in new[] { "--editing-host", Path.Combine(root, "editing-settings"), path }) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start disposable editor.");
        try
        {
            var window = WaitFor(() =>
            {
                child.Refresh();
                return child.MainWindowHandle != IntPtr.Zero ? AutomationElement.FromHandle(child.MainWindowHandle) : null;
            }, "editor window");
            var viewport = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "TextViewport"), "file viewport");
            var value = (ValuePattern)viewport.GetCurrentPattern(ValuePattern.Pattern);
            string Read() => value.Current.Value;
            void Expect(string value, string description) => WaitFor(() => Read() == value ? viewport : null, description);
            Expect(source, "editable contents");
            value.SetValue(saved);
            Expect(saved, "updated accessible editor value");
            var fileMenu = WaitFor(() => Find(window, AutomationElement.AutomationIdProperty, "FileMenu"), "File menu");
            ((ExpandCollapsePattern)fileMenu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            var save = WaitFor(() => Find(fileMenu, AutomationElement.AutomationIdProperty, "SaveFileItem") is { } item &&
                item.Current.IsEnabled ? item : null, "enabled Save menu item");
            ((InvokePattern)save.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            var expected = encoding.GetPreamble().Concat(encoding.GetBytes(saved)).ToArray();
            WaitFor(() => ReadShared(path) is { } bytes && bytes.SequenceEqual(expected) ? window : null,
                "File → Save with exact source bytes");
            value.SetValue(draft);
            Expect(draft, "post-save dirty edit");
            var close = WaitFor(() => Find(window, AutomationElement.NameProperty, "Close native-editing.txt"), "close document tab");
            var ticket = Task.Run(() => ((InvokePattern)close.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
            Answer("2"); // Cancel closing the tab.
            ticket.GetAwaiter().GetResult();
            Expect(draft, "Cancel retaining the dirty tab");
            if (!child.CloseMainWindow()) throw new InvalidOperationException("Could not request window close.");
            Answer("7"); // Discard on window close.
            if (!child.WaitForExit(5000) || child.ExitCode != 0 || File.ReadAllText(path) != saved)
                throw new InvalidOperationException("Discard should close the window and leave the saved text intact.");

            void Answer(string id)
            {
                var dialog = WaitFor(() => Find(window, AutomationElement.NameProperty, "Unsaved Changes") ??
                    AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
                        new PropertyCondition(AutomationElement.NameProperty, "Unsaved Changes"),
                        new PropertyCondition(AutomationElement.ProcessIdProperty, child.Id))), "unsaved changes prompt");
                var reply = WaitFor(() => Find(dialog, AutomationElement.AutomationIdProperty, id), "unsaved changes decision");
                ((InvokePattern)reply.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
        }
        Console.WriteLine("PASS native accessible editing, File → Save, and Cancel/Discard on tab/window close");
    }

    private static AutomationElement? Find(AutomationElement parent, AutomationProperty property, string value) =>
        parent.FindFirst(TreeScope.Descendants, new PropertyCondition(property, value));

    private static byte[]? ReadShared(string path)
    {
        // The replacement protocol can briefly have no destination, or hold the new file exclusively.
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (IOException error) when (error is FileNotFoundException || (error.HResult & 0xffff) == 32)
        {
            return null;
        }
    }

    private static AutomationElement WaitFor(Func<AutomationElement?> read, string description)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            if (read() is { } result) return result;
            Thread.Sleep(20);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(6));
        throw new InvalidOperationException($"Timed out waiting for {description}.");
    }
}
