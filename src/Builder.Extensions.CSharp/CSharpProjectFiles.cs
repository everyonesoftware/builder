namespace Builder.Extensions.CSharp;

// What counts as C# and which file to load. The host shouldn't need to know either.
internal static class CSharpProjectFiles
{
    internal static bool IsSource(string path) => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProjectOrSolution(string path) => IsProject(path) || IsSolution(path);

    internal static bool Matches(string path) => IsSource(path) || IsProjectOrSolution(path);

    /// <summary>Whether a change to this path, relative to the folder, can change the code structure.</summary>
    internal static bool AffectsStructure(string relativePath, bool structural)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // A structural event can represent a whole subtree, even when the path is now gone.
        return (IsStructureInput(parts[^1]) || structural && !SkipDirectory(parts[^1])) &&
            !parts.Take(parts.Length - 1).Any(SkipDirectory);
    }

    internal static bool IsStructureInput(string name) => IsSource(name) || IsProject(name) || name == "Directory.Build.props";

    internal static bool SkipDirectory(string name) => name.StartsWith('.') || IgnoredDirectories.Contains(name);

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", "node_modules", "vendor", "packages", "artifacts", "TestResults" };

    /// <summary>The single top-level solution, or the single project if there is no solution.</summary>
    internal static string? PickDefault(IReadOnlyCollection<string> topLevelFiles)
    {
        var solutions = topLevelFiles.Where(IsSolution).Take(2).ToArray();
        if (solutions.Length != 0) return solutions.Length == 1 ? solutions[0] : null;
        var projects = topLevelFiles.Where(IsProject).Take(2).ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    internal static bool IsProject(string path) => Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase);

    private static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";
}
