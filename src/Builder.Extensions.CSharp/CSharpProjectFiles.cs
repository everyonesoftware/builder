namespace Builder.Extensions.CSharp;

// What counts as C# and which file to load. The host shouldn't need to know either.
internal static class CSharpProjectFiles
{
    internal static bool IsSource(string path) => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProjectOrSolution(string path) => IsProject(path) || IsSolution(path);

    internal static bool Matches(string path) => IsSource(path) || IsProjectOrSolution(path);

    /// <summary>The single top-level solution, or the single project if there is no solution.</summary>
    internal static string? PickDefault(IReadOnlyCollection<string> topLevelFiles)
    {
        var solutions = topLevelFiles.Where(IsSolution).Take(2).ToArray();
        if (solutions.Length != 0) return solutions.Length == 1 ? solutions[0] : null;
        var projects = topLevelFiles.Where(IsProject).Take(2).ToArray();
        return projects.Length == 1 ? projects[0] : null;
    }

    private static bool IsProject(string path) => Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase);

    private static bool IsSolution(string path) => Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx";
}
