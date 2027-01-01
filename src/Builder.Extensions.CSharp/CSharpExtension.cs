using Builder.Extensions.Api;
using Builder.Extensions.Lsp;

namespace Builder.Extensions.CSharp;

/// <summary>The C#/.NET extension, as the host registers it.</summary>
public sealed class CSharpExtension : ILanguageServerExtension
{
    public const string ExtensionId = "CSharp";

    public string Id => ExtensionId;
    public ExtensionIcon Icon => CSharpArtwork.Extension;
    public string LanguageName => "C#";
    public ILanguageServerTool Tool { get; } = new RoslynTool();
    public bool OpensIndentedBlock(string textBeforeCaret) =>
        CSharpIndentation.OpensBlock(textBeforeCaret);
    public string Name => "C#/.NET";
    public string Summary => "Highlighting, diagnostics, and navigation from the Roslyn Language Server.";
    // Earlier "csharp" settings controlled an inert parser, not MSBuild execution, so they don't carry over.
    public string ModeKey => "csharp-roslyn";
    public string ApprovalKey => "CSharpRoslyn";
    public string TrustHint => "Roslyn evaluates MSBuild projects and can run project code. Only enable C#/.NET in folders you trust.";
    public int MaxSourceLength => CSharpLanguageServer.MaxSourceLength;
    public IReadOnlyList<string> ProjectFilePatterns { get; } = ["*.csproj", "*.sln", "*.slnx"];

    public bool Supports(string filePath) => CSharpProjectFiles.IsSource(filePath);
    public bool MatchesFolder(string filePath) => CSharpProjectFiles.Matches(filePath);
    public string? PickDefaultProject(IReadOnlyCollection<string> topLevelFiles) => CSharpProjectFiles.PickDefault(topLevelFiles);
    public bool AffectsProject(string relativePath, bool structural, bool directory) =>
        CSharpProjectFiles.AffectsProject(relativePath, structural, directory);
    public bool AffectsCodeStructure(string relativePath, bool structural) =>
        CSharpProjectFiles.AffectsStructure(relativePath, structural);

    public ILanguageServer CreateServer(string executable, IExtensionWorkspace folder, IExtensionGrant grant, LspLauncher launch) =>
        new CSharpLanguageServer(executable, folder, grant, launch);

    public ICodeStructureProvider CreateCodeStructure() => new CSharpCodeStructure();
}
