using System.Diagnostics;
using System.Text;
using Builder.Core;

internal static class WorkspaceSearchTests
{
    public static void FilesAndContents()
    {
        using var fixture = new Fixture();
        var partial = fixture.Write("a-q[+]tail", "different");
        var exact = fixture.Write("q[+]", "🌱 q[+] Q[+]\r\nignored\rQ[+]\u2028last", Encoding.BigEndianUnicode);
        var open = fixture.Write("other.txt", "old disk text");
        var buffers = new Dictionary<string, TextDocument> { [open] = TextDocument.Open(open).WithText("\tQ[+] edited") };
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], CancellationToken.None);
        var batches = new List<IReadOnlyList<SearchHit>>();
        var summary = WorkspaceSearch.Search(catalog, buffers, "Q[+]", SearchMode.All, batches.Add, CancellationToken.None);
        Check(batches.Count >= 2 && batches.All(batch => batch.All(hit => hit.Line.HasValue == batch[0].Line.HasValue)),
            "Reports filename and content phases separately");
        var filenameHits = batches.TakeWhile(batch => batch[0].Line is null).SelectMany(batch => batch);
        Check(filenameHits.SequenceEqual([
            new SearchHit(exact, "q[+]", null, 0, 4, "q[+]", 0),
            new SearchHit(partial, "a-q[+]tail", null, 2, 4, "a-q[+]tail", 2),
        ]), "Ranks exact basename first with literal case-insensitive coordinates");
        var content = batches.SkipWhile(batch => batch[0].Line is null).SelectMany(batch => batch).ToArray();
        Check(content.SequenceEqual([
            new SearchHit(open, "other.txt", 0, 1, 4, "\tQ[+] edited", 1),
            new SearchHit(exact, "q[+]", 0, 3, 4, "🌱 q[+] Q[+]", 3),
            new SearchHit(exact, "q[+]", 2, 0, 4, "Q[+]", 0),
        ]), "Searches editor snapshots and BOM text once per line using UTF-16 offsets");
        Check(summary == new SearchSummary(0, false), "Complete search summary");
    }

    public static void Limits()
    {
        using var fixture = new Fixture();
        var path = fixture.Write("lines.txt", string.Concat(Enumerable.Repeat("hit\n", 1000)));
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var batches = new List<IReadOnlyList<SearchHit>>();
        var summary = WorkspaceSearch.Search(catalog, NoBuffers, "hit", SearchMode.Contents, batches.Add, default);
        Check(batches.Count > 1 && batches.All(batch => batch.Count <= 32), "Emits bounded batches");
        Check(!summary.Truncated && batches.Sum(batch => batch.Count) == 1000, "Exactly full is not truncated");
        File.AppendAllText(path, "hit");
        batches.Clear();
        summary = WorkspaceSearch.Search(catalog, NoBuffers, "hit", SearchMode.Contents, batches.Add, default);
        Check(summary.Truncated && batches.Sum(batch => batch.Count) == 1000, "An extra matching line is truncated");
    }

    public static void SparseHitsStreamBeforeCompletion()
    {
        using var fixture = new Fixture();
        fixture.Write("a-first.txt", "needle");
        var later = fixture.Write("z-later.txt", "no match");
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var reports = 0;
        var summary = WorkspaceSearch.Search(catalog, NoBuffers, "needle", SearchMode.Contents, batch =>
        {
            Check(batch.Single().RelativePath == "a-first.txt", "First content batch contains the sparse hit");
            reports++;
            File.Delete(later);
        }, default);
        Check(reports == 1 && summary.Skipped == 1, "A sparse first content hit must arrive before reading later files");

        var firstName = fixture.Write("a-needle.txt", "first");
        var laterName = fixture.Write("z-needle.txt", "later");
        catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var firstNameWasShown = false;
        summary = WorkspaceSearch.Search(catalog, NoBuffers, "needle", SearchMode.Filenames, batch =>
        {
            Check(batch.Single().Path == firstName, "The first filename hit arrives without waiting for the next candidate");
            firstNameWasShown = true;
        }, default, (path, token) =>
        {
            if (path == laterName)
            {
                Check(firstNameWasShown, "Do not validate the next filename before showing the first match");
                throw new IOException("Unreadable fixture");
            }
            return TextDocument.Open(path, token);
        });
        Check(firstNameWasShown && summary.Skipped == 1, "A delayed filename candidate cannot hold back the first result");
    }

    public static void Snippets()
    {
        using var fixture = new Fixture();
        var line = new string('a', 600) + "🌱 Needle" + new string('b', 600);
        fixture.Write("long.txt", line);
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var hits = new List<SearchHit>();
        var summary = WorkspaceSearch.Search(catalog, NoBuffers, "needle", SearchMode.Contents, hits.AddRange, default);
        var hit = hits.Single();
        Check(hit.Column == 603 && hit.Length == 6 && hit.SnippetColumn > 0 && hit.Text.Length <= 240,
            "Long snippets are bounded but source offsets are unchanged");
        var start = hit.SnippetColumn;
        Check(start >= 80 && hit.Text.Length - start >= 80 && hit.Text.Substring(start, hit.Length) == "Needle"
            && line.AsSpan(hit.Column - hit.SnippetColumn, hit.Text.Length).SequenceEqual(hit.Text), "Snippet is centered and maps to original text");
        Check(summary == new SearchSummary(0, false), "Cropping does not truncate results");
    }

    public static void SkippedContent()
    {
        using var fixture = new Fixture();
        File.WriteAllBytes(Path.Combine(fixture.Root, "test-binary"), [0x41, 0, 0x42]);
        using (var stream = File.Create(Path.Combine(fixture.Root, "test-huge"))) stream.SetLength(8 * 1024 * 1024 + 1);
        var vanished = fixture.Write("test-vanished", "test");
        fixture.Write("test-normal", "no matching text");
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        File.Delete(vanished);
        var hits = new List<SearchHit>();
        var summary = WorkspaceSearch.Search(catalog, NoBuffers, "test", SearchMode.Filenames, hits.AddRange, default);
        Check(summary == new SearchSummary(3, false) && hits.Count == 1 && hits[0] is { Line: null, RelativePath: "test-normal" },
            "Filename results exclude binary, oversized, and vanished matches");
        hits.Clear();
        summary = WorkspaceSearch.Search(catalog, NoBuffers, "test", SearchMode.All, hits.AddRange, default);
        Check(summary == new SearchSummary(3, false) && hits.Count == 1 && hits[0] is { Line: null, RelativePath: "test-normal" },
            "Combined search never emits ineligible matches or counts a failed file twice");
        hits.Clear();
        summary = WorkspaceSearch.Search(catalog, NoBuffers, "test", SearchMode.Contents, hits.AddRange, default);
        Check(summary == new SearchSummary(3, false) && hits.Count == 0, "Content mode counts each unavailable file once");
    }

    public static void Cancellation()
    {
        using var fixture = new Fixture();
        using var stop = new CancellationTokenSource();
        fixture.Write("hit", "hit");
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var reports = 0;
        Canceled(() => WorkspaceSearch.Search(catalog, NoBuffers, "hit", SearchMode.All, _ => { reports++; stop.Cancel(); }, stop.Token));
        Check(reports == 1, "Cancellation stops later callbacks");
        Canceled(() => WorkspaceSearch.FindFiles(fixture.Root, [], stop.Token));
    }

    public static void Scope()
    {
        using var fixture = new Fixture();
        using var outside = new Fixture();
        var external = outside.Write("outside.txt", "needle");
        var inside = fixture.Write("src/inside.txt", "needle");
        fixture.Write(".git/config", "needle");
        fixture.Write("src/bin/output.txt", "needle");
        fixture.Write("obj/temp.txt", "needle");
        fixture.Write("src/node_modules/index.js", "needle");
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [external], default);
        Check(catalog.Files.SequenceEqual([new SearchFile(inside, Path.Combine("src", "inside.txt"))]) && catalog.Skipped == 0,
            "Workspace search is scoped to root, hiding default directories without counting them as errors");
        var added = fixture.Write("new.txt", "needle");
        Check(WorkspaceSearch.FindFiles(fixture.Root, [], default).Files.Any(file => file.Path == added)
            && catalog.Files.Count == 1, "A new discovery sees changes without mutating a previous snapshot");
        var document = TextDocument.Open(external);
        File.Delete(external);
        catalog = WorkspaceSearch.FindFiles(null, [external, external, inside], default);
        Check(catalog.Files.SequenceEqual([new SearchFile(inside, "inside.txt"), new SearchFile(external, "outside.txt")]),
            "Rootless search deduplicates open paths, retaining files with live buffers even if deleted");
        var hits = new List<SearchHit>();
        var summary = WorkspaceSearch.Search(catalog, new Dictionary<string, TextDocument> { [external] = document },
            "needle", SearchMode.Contents, hits.AddRange, default);
        Check(hits.Count == 2 && summary == new SearchSummary(0, false), "Rootless search reads the open snapshot for a deleted file");
        var removedDirectory = outside.Write("gone/held.txt", "another needle");
        var held = TextDocument.Open(removedDirectory);
        Directory.Delete(Path.GetDirectoryName(removedDirectory)!, recursive: true);
        catalog = WorkspaceSearch.FindFiles(null, [removedDirectory], default);
        hits.Clear();
        summary = WorkspaceSearch.Search(catalog, new Dictionary<string, TextDocument> { [removedDirectory] = held },
            "needle", SearchMode.Contents, hits.AddRange, default);
        Check(hits.Count == 1 && summary == new SearchSummary(0, false), "Rootless search retains an open buffer whose directory disappeared");
    }

    public static void RedirectedPaths()
    {
        using var outside = new Fixture();
        using var fixture = new Fixture();
        var outsideFile = outside.Write("secret.txt", "outside needle");
        var old = fixture.Write("swap/secret.txt", "original");
        var link = Path.Combine(fixture.Root, "link");
        MakeDirectoryLink(link, outside.Root);
        fixture.Cleanup.Add(() => Directory.Delete(link));
        var fileLink = Path.Combine(fixture.Root, "file-link.txt");
        try { File.CreateSymbolicLink(fileLink, outsideFile); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine("SKIP File symlink fixture (Windows symlink privilege unavailable)");
        }
        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        Check(catalog.Files.Count == 1 && catalog.Files[0].Path == old, "Neither directory nor file redirects enter the catalog");
        Check(WorkspaceSearch.FindFiles(link, [], default).Files.Count == 0, "Redirected roots are not followed");
        Check(WorkspaceSearch.FindFiles(null, [Path.Combine(link, "secret.txt"), fileLink], default)
            .Files.All(file => file.Path == fileLink && !File.Exists(fileLink)), "Explicit paths cannot use redirects");

        var swap = Path.GetDirectoryName(old)!;
        Directory.Delete(swap, recursive: true);
        MakeDirectoryLink(swap, outside.Root);
        fixture.Cleanup.Add(() => Directory.Delete(swap));
        var hits = new List<SearchHit>();
        var summary = WorkspaceSearch.Search(catalog, NoBuffers, "needle", SearchMode.Contents, hits.AddRange, default);
        Check(hits.Count == 0 && summary.Skipped == 1, "A cached catalog cannot read a newly redirected path");
    }

    public static void IgnoreRules()
    {
        using var fixture = new Fixture();
        string[] excluded = ["anchor.txt", "root.log", "src/a.log", "src/local.txt", "src/temp/escape.txt",
            "cache/gen1.c", "cache/deep/down/gen2.h", "#scratch"];
        string[] included = [".gitignore", "src/.gitignore", "src/anchor.txt", "src/keep.log", "src/deep/local.txt",
            "cache/deep/down/gen12.h", "elsewhere/cache/gen1.c", "temp"];
        foreach (var relative in excluded.Concat(included).Where(path => !path.EndsWith(".gitignore", StringComparison.Ordinal)))
            fixture.Write(relative, "needle");
        fixture.Write(".gitignore", "/anchor.txt\n*.log\ntemp/\n!temp/escape.txt\ncache/**/gen?.[ch]\n\\#scratch\n");
        fixture.Write("src/.gitignore", "!keep.log\n/local.txt\n");

        var catalog = WorkspaceSearch.FindFiles(fixture.Root, [], default);
        var actual = catalog.Files.Select(file => file.RelativePath.Replace(Path.DirectorySeparatorChar, '/')).ToHashSet();
        Check(actual.SetEquals(included) && catalog.Skipped == 0, "Unexpected ignored-path catalog: " + string.Join(", ", actual));
    }

    private static void MakeDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(path, target); return; }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{path}\" \"{target}\"")
            { UseShellExecute = false, CreateNoWindow = true })!;
        Check(process.WaitForExit(5_000) && process.ExitCode == 0, "Created a directory junction fixture");
    }

    private static void Canceled(Action action)
    {
        try { action(); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Expected cancellation");
    }

    private static readonly IReadOnlyDictionary<string, TextDocument> NoBuffers = new Dictionary<string, TextDocument>();

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("builder-search-").FullName;

        public string Write(string path, string text, Encoding? encoding = null)
        {
            var fullPath = Path.GetFullPath(Path.Combine(Root, path));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, text, encoding ?? Encoding.UTF8);
            return fullPath;
        }

        public List<Action> Cleanup { get; } = [];

        public void Dispose()
        {
            foreach (var action in Cleanup) action();
            Directory.Delete(Root, recursive: true);
        }
    }
}
