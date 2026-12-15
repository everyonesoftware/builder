namespace Builder.Windows.Extensions;

internal sealed record MsBuildInlay(int Offset, bool BeforeLine, string Xml, ElementDocumentation Help)
{
    private static readonly Uri SdkOverview = new("https://learn.microsoft.com/en-us/dotnet/core/project-sdk/overview");
    private const string DefaultCompile = "<Compile Include=\"**/*$(DefaultLanguageSourceExtension)\" Exclude=\"$(DefaultItemExcludes);$(DefaultExcludesInProjectFolder)\" Condition=\"'$(EnableDefaultCompileItems)' == 'true'\" />";

    internal static MsBuildInlay[] ForSdk(string? sdk, string? path, int opening, int closing, bool closingBeforeLine)
    {
        // Only synthesize the unambiguous, single, unversioned Sdk attribute form. Never load the SDK.
        if (path is null || !MsBuildAnalysis.IsProject(path) || sdk is not { Length: > 0 and <= 100 } ||
            sdk.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) || opening < 0 || closing < 0)
            return [];
        MsBuildInlay PropsOrTargets(string name, int offset, bool before, string placement) => new(offset, before,
            $"<Import Project=\"{name}\" Sdk=\"{sdk}\" />",
            new("Implicit SDK import", $"MSBuild imports {name} {placement} the project's own elements. This row isn't part of the project file.\n\nSource: {sdk}/Sdk/{name}", SdkOverview));
        var props = PropsOrTargets("Sdk.props", opening, false, "before");
        var targets = PropsOrTargets("Sdk.targets", closing, closingBeforeLine, "after");
        if (sdk != "Microsoft.NET.Sdk" || !path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return [props, targets];
        return [props, new(opening, false, DefaultCompile, new("SDK default compile rule",
            "This .NET SDK rule normally includes C# files matching **/*.cs, subject to the rule's exclusions and conditions. Its enclosing ItemGroup also requires EnableDefaultItems to be true. This is an imported rule, not an evaluated file list.\n\nSource: Microsoft.NET.Sdk/targets/Microsoft.NET.Sdk.DefaultItems.props",
            SdkOverview)), targets];
    }
}
