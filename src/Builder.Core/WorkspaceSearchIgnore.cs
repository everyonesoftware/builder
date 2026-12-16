using System.Text;
using System.Text.RegularExpressions;

namespace Builder.Core;

// Workspace-local .gitignore rules only. No Git index/config, parent-workspace,
// info/exclude or global rules; matching is case-sensitive and POSIX character classes are not supported.
internal sealed class WorkspaceSearchIgnore(int prefixLength, List<WorkspaceSearchIgnore.Rule> rules, WorkspaceSearchIgnore? parent)
{
    private WorkspaceSearchIgnore? Parent { get; } = parent;
    internal sealed record Rule(Regex Pattern, bool Anchored, bool DirectoryOnly, bool Include);

    public static WorkspaceSearchIgnore? Read(string directory, int prefixLength,
        WorkspaceSearchIgnore? inherited, CancellationToken token, Func<string, CancellationToken, TextDocument> readDocument, ref int skipped)
    {
        var path = Path.Combine(directory, ".gitignore");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return inherited;
            var document = readDocument(path, token);
            if (document.Text.Length > 256 * 1024 || document.LineCount > 4096)
            {
                skipped++;
                return inherited;
            }
            var rules = new List<Rule>();
            var incomplete = false;
            for (var line = 0; line < document.LineCount; line++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var rule = Parse(document.GetLine(line));
                    if (rule is not null) rules.Add(rule);
                }
                catch (NotSupportedException) { incomplete = true; }
                catch (ArgumentException) { /* A malformed pattern matches nothing. */ }
            }
            if (incomplete) skipped++;
            return rules.Count == 0 ? inherited : new(prefixLength, rules, inherited);
        }
        catch (FileNotFoundException) { return inherited; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            skipped++;
            return inherited;
        }
    }

    public bool Excludes(string relative, string name, bool isDirectory, CancellationToken token)
    {
        for (WorkspaceSearchIgnore? scope = this; scope is not null; scope = scope.Parent)
            if (scope.MatchLocal(relative, name, isDirectory, token) is { } excluded) return excluded;
        return false;
    }

    private bool? MatchLocal(string relative, string name, bool isDirectory, CancellationToken token)
    {
        for (var index = rules.Count - 1; index >= 0; index--)
        {
            token.ThrowIfCancellationRequested();
            var rule = rules[index];
            if ((!rule.DirectoryOnly || isDirectory) && rule.Pattern.IsMatch(rule.Anchored ? relative.AsSpan(prefixLength) : name.AsSpan()))
                return !rule.Include;
        }
        return null;
    }

    private static Rule? Parse(ReadOnlySpan<char> glob)
    {
        while (!glob.IsEmpty && glob[^1] == ' ' && !IsEscaped(glob, glob.Length - 1)) glob = glob[..^1];
        if (glob.IsEmpty || glob[0] == '#') return null;
        var include = glob[0] == '!';
        if (include) glob = glob[1..];
        if (glob.IsEmpty) return null;
        if (glob.Length > 1024 || (glob.IndexOf("[:".AsSpan(), StringComparison.Ordinal) > 0 && glob.Contains(":]".AsSpan(), StringComparison.Ordinal)))
            throw new NotSupportedException();
        var directoryOnly = glob[^1] == '/' && !IsEscaped(glob, glob.Length - 1);
        if (directoryOnly) glob = glob[..^1];
        var anchored = glob.Contains('/');
        if (!glob.IsEmpty && glob[0] == '/') glob = glob[1..];
        if (glob.IsEmpty) return null;
        var expression = new StringBuilder(@"\A");
        for (var index = 0; index < glob.Length; index++)
        {
            var character = glob[index];
            switch (character)
            {
                case '\\':
                    if (++index == glob.Length) return null;
                    AppendLiteral(expression, glob[index]);
                    break;
                case '*':
                    var start = index;
                    while (index + 1 < glob.Length && glob[index + 1] == '*') index++;
                    var globStar = index == start + 1 && (start == 0 || glob[start - 1] == '/');
                    if (globStar && index + 1 < glob.Length && glob[index + 1] == '/')
                    {
                        expression.Append("(?:[^/]+/)*");
                        index++;
                    }
                    else if (globStar && start != 0 && index + 1 == glob.Length) expression.Append(".*");
                    else expression.Append("[^/]*");
                    break;
                case '?':
                    expression.Append("[^/]");
                    break;
                case '[':
                    if (!AppendClass(expression, glob, ref index)) return null;
                    break;
                default:
                    AppendLiteral(expression, character);
                    break;
            }
        }
        expression.Append(@"\z");
        return new(new Regex(expression.ToString(), RegexOptions.NonBacktracking | RegexOptions.Singleline), anchored, directoryOnly, include);
    }

    private static bool AppendClass(StringBuilder expression, ReadOnlySpan<char> glob, ref int index)
    {
        expression.Append('[');
        var start = index + 1;
        if (start < glob.Length && glob[start] is '!' or '^') { expression.Append('^'); start++; }
        for (var cursor = start; cursor < glob.Length; cursor++)
        {
            var character = glob[cursor];
            if (character == ']' && cursor != start)
            {
                expression.Append("-[/]]"); // Git wildcards never match a path separator here.
                index = cursor;
                return true;
            }
            if (character == '\\')
            {
                if (++cursor == glob.Length) return false;
                character = glob[cursor];
                if (character == '-') expression.Append('\\');
            }
            if (character is '\\' or '[' or ']' or '^') expression.Append('\\');
            expression.Append(character);
        }
        return false;
    }

    private static bool IsEscaped(ReadOnlySpan<char> text, int index)
    {
        var start = index;
        while (start > 0 && text[start - 1] == '\\') start--;
        return ((index - start) & 1) != 0;
    }

    private static void AppendLiteral(StringBuilder text, char character)
    {
        if (character is '.' or '$' or '^' or '{' or '}' or '(' or ')' or '[' or ']' or '*' or '+' or '?' or '|' or '\\') text.Append('\\');
        text.Append(character);
    }
}
