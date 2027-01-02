namespace Builder.Extensions.MSBuild;

internal sealed record MsBuildPropertySource(string Path, int Line, string Value, string? Condition, bool InTarget);

internal sealed record MsBuildPropertyTrace(string? Project, string? Note,
    IReadOnlyDictionary<string, List<MsBuildPropertySource>> Sources);
