using System.IO;
using System.Windows.Threading;
using Builder.Extensions.Api;
using Builder.Extensions.CSharp;
using Builder.Extensions.Files;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static class CodeStructureChecks
{
    internal static void Run(string root)
    {
        CheckUpdates(Directory.CreateDirectory(Path.Combine(root, "structure")).FullName);
        CheckLinks(Directory.CreateDirectory(Path.Combine(root, "linked")).FullName);
        CheckCache(Directory.CreateDirectory(Path.Combine(root, "cached")).FullName,
            Path.Combine(root, "cache", "model.json"));
        CheckWatcher(Directory.CreateDirectory(Path.Combine(root, "watched")).FullName);
        Console.WriteLine("PASS C# code structure updates only what changed, and never goes stale");
    }

    private static void CheckUpdates(string folder)
    {
        string At(string relative) =>
            Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar));
        void Write(string relative, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
            File.WriteAllText(At(relative), text);
        }
        Write("A/A.csproj", "<Project />");
        Write("A/One.cs", "class One { }");
        Write("B/B.csproj", "<Project />");
        Write("B/Two.cs", "class Two { }");

        var identity = LocalFile.DirectoryIdentity(folder)!.Value;
        var space = new LocalExtensionWorkspace(folder, identity);
        using var structure = new CSharpCodeStructure();
        structure.Start(space, new ExtensionGrant(() => true, new object()));

        string Types(string project)
        {
            var group = "project:" + At($"{project}/{project}.csproj");
            var detail = structure.DescribeGroupAsync(group, default).GetAwaiter().GetResult();
            return detail is null ? "" : string.Join(" ",
                detail.Items.Where(item => item.Shape == CodeItemShape.Type)
                    .Select(item => item.Name)
                    .Order(StringComparer.Ordinal));
        }
        void Notify(params string[] paths) => structure.FilesChanged([.. paths.Select(At)]);
        void Expect(string project, string types, string what) =>
            Require(Types(project) == types, $"{what}: expected '{types}', got '{Types(project)}'");

        Expect("A", "One", "first build");
        Expect("B", "Two", "first build");

        // B changes without a notification, which shows that only A's file is read.
        Write("B/Two.cs", "class Unannounced { }");
        Write("A/One.cs", "class Edited { }");
        Notify("A/One.cs");
        Expect("A", "Edited", "a changed file is read again");
        Expect("B", "Two", "an unchanged file is not read again");
        structure.FilesChanged([]);
        Expect("B", "Unannounced", "an unknown change reads everything");

        Write("A/Added.cs", "class Added { }");
        Notify("A/Added.cs");
        Expect("A", "Added Edited", "a new file");
        File.Delete(At("A/Added.cs"));
        Notify("A/Added.cs");
        Expect("A", "Edited", "a deleted file");

        Write("A/One.tmp", "class Saved { }");
        File.Move(At("A/One.tmp"), At("A/One.cs"), overwrite: true);
        Notify("A/One.tmp", "A/One.cs");
        Expect("A", "Saved", "a save that replaces the file");

        File.Move(At("A/One.cs"), At("A/Renamed.cs"));
        Notify("A/One.cs", "A/Renamed.cs");
        Expect("A", "Saved", "a renamed file");

        Write("Outside/Moved.cs", "class Moved { }");
        Notify("Outside/Moved.cs");
        Directory.Move(At("Outside"), At("A/Inside"));
        Notify("Outside", "A/Inside");
        Expect("A", "Moved Saved", "a directory moved in");
        Directory.Move(At("A/Inside"), At("A/Elsewhere"));
        Notify("A/Inside", "A/Elsewhere");
        Expect("A", "Moved Saved", "a renamed directory");
        Directory.Delete(At("A/Elsewhere"), recursive: true);
        Notify("A/Elsewhere");
        Expect("A", "Saved", "a deleted directory");

        structure.DocumentChanged(At("A/Renamed.cs"), "class Unsaved { }");
        Expect("A", "Unsaved", "unsaved text");
        structure.DocumentChanged(At("A/Renamed.cs"), null);
        Expect("A", "Saved", "reverting to the file on disk");

        Write("A/A.csproj",
            "<Project><ItemGroup>" +
            "<ProjectReference Include=\"../B/B.csproj\" />" +
            "</ItemGroup></Project>");
        Notify("A/A.csproj");
        var top = structure.ListGroupsAsync(default).GetAwaiter().GetResult();
        Require(top.Links.Count == 1, "a changed project file");
    }

    private static void CheckLinks(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "App.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(folder, "Types.cs"), """
            using System;
            using System.Collections.Generic;
            class Item { public static void Touch() { } }
            class Key { }
            class Direct { }
            class Element { }
            class Positional { }
            class Argument { }
            class Box<T> { }
            class Boxed { }
            record Row(Positional[] Cells);
            class Holder
            {
                private Direct? field;
                public IReadOnlyList<Item> Items { get; } = [];
                private Dictionary<Key, (Element, int)> map = [];
                private Box<Boxed> box = new();
                private Func<Argument, bool>? filter;
                public Direct? Computed => field;
                private static Key? shared;
                void Run() { Item.Touch(); }
            }
            """);
        var space = new LocalExtensionWorkspace(folder,
            LocalFile.DirectoryIdentity(folder)!.Value);
        using var structure = new CSharpCodeStructure();
        structure.Start(space, new ExtensionGrant(() => true, new object()));
        var detail = structure.DescribeGroupAsync(
            "project:" + Path.Combine(folder, "App.csproj"), default).GetAwaiter().GetResult()!;
        var names = detail.Items.ToDictionary(item => item.Id, item => item.Name);

        string Linked(string from, CodeLinkKind kind) => string.Join(" ", detail.Links
            .Where(link => link.Kind == kind && names[link.FromId] == from)
            .Select(link => names[link.ToId]).Order(StringComparer.Ordinal));
        void Expect(string from, CodeLinkKind kind, string types) => Require(
            Linked(from, kind) == types,
            $"{from} {kind}: expected '{types}', got '{Linked(from, kind)}'");

        Expect("Holder", CodeLinkKind.HasField, "Box<T> Direct Element Item Key");
        Expect("Holder", CodeLinkKind.Uses, "Argument Box<T> Boxed Direct Element Item Key");
        Expect("Row", CodeLinkKind.HasField, "Positional");
    }

    // A later session starts from the cache, but shows only what the folder holds now.
    private static void CheckCache(string folder, string cacheFile)
    {
        var source = Path.Combine(folder, "One.cs");
        var manifest = Path.Combine(folder, "App.csproj");
        File.WriteAllText(manifest, "<Project />");
        File.WriteAllText(source, "class One { }");
        File.WriteAllText(Path.Combine(folder, "Two.cs"), "class Two { }");
        var space = new LocalExtensionWorkspace(folder,
            LocalFile.DirectoryIdentity(folder)!.Value);

        (string Types, int Declarations) Load(string? unsaved = null)
        {
            using var structure = new CSharpCodeStructure();
            structure.Start(space, new ExtensionGrant(() => true, new object()), cacheFile);
            if (unsaved is not null) structure.DocumentChanged(source, unsaved);
            var detail = structure.DescribeGroupAsync("project:" + manifest, default)
                .GetAwaiter().GetResult()!;
            structure.Settled.GetAwaiter().GetResult();
            return (string.Join(" ", detail.Items.Where(item => item.Shape == CodeItemShape.Type)
                .Select(item => item.Name).Order(StringComparer.Ordinal)), structure.Declarations);
        }
        void Expect((string, int) got, string types, int declarations, string what) =>
            Require(got == (types, declarations),
                $"{what}: expected {(types, declarations)}, got {got}");

        Expect(Load(), "One Two", 1, "no cache yet");
        Expect(Load(), "One Two", 0, "an unchanged folder");

        // The same length and time as before, so only the content tells.
        var written = File.GetLastWriteTimeUtc(source);
        File.WriteAllText(source, "class Uno { }");
        File.SetLastWriteTimeUtc(source, written);
        Expect(Load(), "Two Uno", 1, "a file changed between sessions");

        Expect(Load("class Unsaved { }"), "Two Unsaved", 1, "unsaved text");
        Require(!File.ReadAllText(cacheFile).Contains("Unsaved"), "unsaved text is not cached");
        Expect(Load(), "Two Uno", 0, "the saved files are still cached");

        File.Delete(Path.Combine(folder, "Two.cs"));
        Expect(Load(), "Uno", 1, "a file deleted between sessions");

        foreach (var damaged in new[] { "", "null", "{\"Version\":", "{\"Projects\":null}" })
        {
            File.WriteAllText(cacheFile, damaged);
            Expect(Load(), "Uno", 1, $"a damaged cache '{damaged}'");
        }
        Expect(Load(), "Uno", 0, "a rewritten cache");
        var other = File.ReadAllText(cacheFile)
            .Replace("\"Version\":\"", "\"Version\":\"older ");
        File.WriteAllText(cacheFile, other);
        Expect(Load(), "Uno", 1, "a cache from another build of the extension");
    }

    // The app's folder watcher says which files changed.
    private static void CheckWatcher(string folder)
    {
        var source = Path.Combine(folder, "Watched.cs");
        File.WriteAllText(source, "class Before { }");
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext());
                var reported = new List<string>();
                using var explorer = new ExplorerFolder(folder, dispatcher, apply => apply(),
                    (_, changes, paths) =>
                {
                    if ((changes & WorkspaceChanges.Whiteboard) != 0) reported.AddRange(paths);
                });
                var opening = explorer.OpenAsync();
                Pump(() => opening.IsCompleted && explorer.WatchersReady, "the folder opens");
                File.WriteAllText(source, "class After { }");
                Pump(() => reported.Contains(source), "the watcher names the changed file");
            }
            catch (Exception error) { failure = error; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException(failure.Message, failure);
    }

    private static void Pump(Func<bool> done, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "Timed out: " + what);
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
