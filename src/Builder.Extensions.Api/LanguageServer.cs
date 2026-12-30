namespace Builder.Extensions.Api;

/// <summary>
/// A running language service for one approved folder. Disposing it ends it. Positions passed in are UTF-16
/// offsets in the supplied text. Text sent with a version is what later position queries must match.
/// </summary>
public interface ILanguageServer : IDisposable
{
    /// <summary>Starts the server if the permission allows, and completes when it stops.</summary>
    Task RunApprovedSessionAsync();

    /// <summary>Loads a project or solution file from the folder. Throws if it can't be loaded.</summary>
    Task OpenProjectAsync(string path, CancellationToken cancellation);

    /// <summary>Highlighting for the editor's text.</summary>
    Task<SourceHighlight[]> AnalyzeAsync(string path, string source, int version, CancellationToken cancellation);

    Task<SourceDiagnostic[]> DiagnosticsAsync(string path, string source, int version, CancellationToken cancellation);

    Task<SourceSymbolHover?> HoverAsync(string path, string source, int offset, CancellationToken cancellation);

    Task<CodeLocation[]> DefinitionAsync(string path, string source, int offset, CancellationToken cancellation);

    Task<CodeLocation[]> ReferencesAsync(string path, string source, int offset, CancellationToken cancellation);

    /// <summary>The editor closed a file.</summary>
    Task CloseAsync(string path);

    /// <summary>Raised on a background thread when highlighting already returned may be out of date.</summary>
    event Action? SemanticTokensRefreshRequested;
}
