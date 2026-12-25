using System.Diagnostics;

namespace Builder.Core;

public enum SearchMode { All, Filenames, Contents }

public sealed record SearchFile(string Path, string RelativePath);

// Column is in the source line (or basename). SnippetColumn is the match start within Text.
// Both use UTF-16, as does Length, which can exceed the visible part of a cropped match.
public sealed record SearchHit(string Path, string RelativePath, int? Line, int Column, int Length, string Text, int SnippetColumn);

// Skipped counts discovery and content failures seen so far, not intentional exclusions.
// Truncated means at least one matching hit was omitted, not merely that the limit was reached.
public sealed record SearchSummary(int Skipped, bool Truncated);

public sealed class SearchCatalog
{
    internal SearchCatalog(IReadOnlyList<SearchFile> files, int skipped) => (Files, Skipped) = (files, skipped);

    public IReadOnlyList<SearchFile> Files { get; }
    public int Skipped { get; }
}

public static class WorkspaceSearch
{
    public const int MaxHits = 1_000;
    private const int BatchSize = 32;
    private const int MaxSnippetLength = 240;
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules" };

    // Runs synchronously; callers with a dispatcher should queue both discovery and search off it.
    public static SearchCatalog FindFiles(string? root, IEnumerable<string> openFiles, CancellationToken token,
        Func<string, CancellationToken, TextDocument>? readDocument = null)
    {
        token.ThrowIfCancellationRequested();
        var files = new List<SearchFile>();
        var skipped = 0;
        if (!string.IsNullOrEmpty(root))
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var directories = new Stack<(string Path, string Prefix, WorkspaceSearchIgnore? Rules)>();
            directories.Push((fullRoot, "", null));
            while (directories.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (IsRedirected(next.Path, token)) continue;
                    var rules = WorkspaceSearchIgnore.Read(next.Path, next.Prefix.Length, next.Rules, token,
                        readDocument ?? TextDocument.Open, ref skipped);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(next.Path))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var name = Path.GetFileName(entry);
                            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) continue;
                            var attributes = File.GetAttributes(entry);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                            var isDirectory = (attributes & FileAttributes.Directory) != 0;
                            if (isDirectory && ExcludedDirectories.Contains(name)) continue;
                            var relative = next.Prefix + name;
                            if (rules?.Excludes(relative, name, isDirectory, token) == true) continue;
                            if (isDirectory) directories.Push((entry, relative + '/', rules));
                            else files.Add(new(entry, Path.GetRelativePath(fullRoot, entry)));
                        }
                        catch (Exception ex) when (IsFileAccessFailure(ex)) { skipped++; }
                    }
                }
                catch (Exception ex) when (IsFileAccessFailure(ex)) { skipped++; }
            }
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var openFile in openFiles)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(openFile);
                if (!seen.Add(path)) continue;
                try
                {
                    if (IsRedirected(path, token) || (File.GetAttributes(path) & FileAttributes.Directory) != 0) continue;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                { /* The editor may still hold a document for this path. */ }
                catch (Exception ex) when (IsFileAccessFailure(ex)) { skipped++; continue; }
                files.Add(new(path, Path.GetFileName(path)));
            }
        }
        var sorted = files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(file => file.RelativePath, StringComparer.Ordinal).ThenBy(file => file.Path, StringComparer.Ordinal);
        var snapshot = Array.AsReadOnly(sorted.ToArray());
        token.ThrowIfCancellationRequested();
        return new(snapshot, skipped);
    }

    // Buffer keys are absolute catalog paths. Batches are reported synchronously on the calling thread.
    public static SearchSummary Search(SearchCatalog catalog, IReadOnlyDictionary<string, TextDocument> buffers,
        string query, SearchMode mode, Action<IReadOnlyList<SearchHit>> report, CancellationToken token,
        Func<string, CancellationToken, TextDocument>? readDocument = null)
    {
        token.ThrowIfCancellationRequested();
        var skipped = catalog.Skipped;
        if (query.Length == 0) return new(skipped, false);
        var hits = new List<SearchHit>(BatchSize);
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        var validated = new Dictionary<string, TextDocument>(StringComparer.Ordinal);
        var caseCandidates = buffers.ToLookup(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        var validationBudget = 512 * 1024;
        var count = 0;
        var firstFilename = true;
        var firstContent = true;
        var lastReport = Stopwatch.GetTimestamp();
        if (mode is SearchMode.All or SearchMode.Filenames)
        {
            foreach (var exact in new[] { true, false })
            {
                foreach (var file in catalog.Files)
                {
                    token.ThrowIfCancellationRequested();
                    FlushIfDue();
                    var name = Path.GetFileName(file.Path);
                    if ((name.Length == query.Length) != exact) continue;
                    var column = name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (column < 0) continue;
                    if (!buffers.ContainsKey(file.Path))
                    {
                        if (ReadCandidate(file.Path) is not { } document) continue;
                        if (mode == SearchMode.All && validated.Count < 64 && document.Text.Length <= validationBudget)
                        {
                            validationBudget -= document.Text.Length;
                            validated.Add(file.Path, document);
                        }
                    }
                    if (!Offer(file, null, column, name)) return new(skipped, true);
                    if (firstFilename)
                    {
                        firstFilename = false;
                        Flush();
                    }
                }
                Flush();
            }
        }
        if (mode is SearchMode.All or SearchMode.Contents)
        {
            foreach (var file in catalog.Files)
            {
                token.ThrowIfCancellationRequested();
                FlushIfDue();
                if (unavailable.Contains(file.Path)) continue;
                if (!buffers.TryGetValue(file.Path, out var document) && !validated.Remove(file.Path, out document))
                    document = ReadCandidate(file.Path);
                if (document is null) continue;
                for (var line = 0; line < document.LineCount; line++)
                {
                    token.ThrowIfCancellationRequested();
                    if ((line & 255) == 0) FlushIfDue();
                    var text = document.GetLine(line);
                    var column = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (column < 0) continue;
                    if (!Offer(file, line, column, text)) return new(skipped, true);
                    if (firstContent)
                    {
                        firstContent = false;
                        Flush();
                    }
                }
            }
            Flush();
        }
        return new(skipped, false);

        TextDocument? ReadCandidate(string path)
        {
            try
            {
                // Windows can supply a reader that validates ancestry and reads one handle.
                TextDocument? disk = null;
                if (readDocument is not null) disk = readDocument(path, token);
                else if (!IsRedirected(path, token)) disk = TextDocument.Open(path, token);
                if (disk is not null)
                {
                    // A case-folded path is only a candidate; distinct files in case-sensitive folders stay separate.
                    foreach (var buffer in caseCandidates[path])
                        if (disk.HasSameFileIdentity(buffer)) return buffer;
                    return disk;
                }
            }
            catch (Exception ex) when (IsFileAccessFailure(ex) || ex is InvalidDataException) { }
            unavailable.Add(path);
            skipped++;
            return null;
        }

        bool Offer(SearchFile file, int? line, int column, ReadOnlySpan<char> text)
        {
            if (count == MaxHits)
            {
                Flush();
                return false;
            }
            var start = 0;
            if (line is not null && text.Length > MaxSnippetLength)
            {
                var context = Math.Max(0, MaxSnippetLength - query.Length) / 2;
                start = Math.Clamp(column - context, 0, text.Length - MaxSnippetLength);
                var end = start + MaxSnippetLength;
                if (char.IsLowSurrogate(text[start]))
                {
                    if (start < column) start++;
                    else if (start > 0) { start--; end--; }
                }
                if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
                text = text[start..end];
            }
            hits.Add(new(file.Path, file.RelativePath, line, column, query.Length, text.ToString(), column - start));
            count++;
            if (hits.Count == BatchSize) Flush();
            return true;
        }

        void FlushIfDue()
        {
            if (hits.Count > 0 && Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 40) Flush();
        }

        void Flush()
        {
            token.ThrowIfCancellationRequested();
            if (hits.Count == 0) return;
            report(hits.ToArray());
            hits.Clear();
            lastReport = Stopwatch.GetTimestamp();
            token.ThrowIfCancellationRequested();
        }
    }

    // This is a best-effort check on mutable paths, not an atomic, handle-relative boundary.
    private static bool IsRedirected(string path, CancellationToken token)
    {
        var chain = new Stack<string>();
        for (string? entry = path; entry is not null; entry = Path.GetDirectoryName(entry)) chain.Push(entry);
        while (chain.TryPop(out var entry))
        {
            token.ThrowIfCancellationRequested();
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }

    private static bool IsFileAccessFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
