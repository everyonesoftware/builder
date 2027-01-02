using System.Xml.Linq;

namespace Builder.Extensions.Api;

/// <summary>A read-only snapshot of the editor buffer, including unsaved changes.</summary>
public interface IExtensionDocument
{
    string FilePath { get; }
    string Text { get; }
}

/// <summary>Optional capability for analyzing a single source snapshot without editor or workspace access.</summary>
public interface ISourceAnalysisExtension
{
    int MaxSourceLength { get; }
    bool Supports(string filePath);

    /// <summary>Runs off the UI thread. Return null when the analysis budget is exceeded.</summary>
    SourceAnalysis? Analyze(IExtensionDocument document, CancellationToken cancellation);
}

/// <summary>Optional capability for asynchronous analysis of a single source snapshot without workspace access.</summary>
public interface IAsyncSourceAnalysisExtension
{
    /// <summary>Analyzes the supplied snapshot, returning null if no analysis is available.</summary>
    Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation);
}

public enum SourceHighlightKind { Key, QuotedValue, PlainValue, Alias, Comment, Heading, Link, Emphasis, Code, Markup, Keyword, Type }

// Offsets and lengths are UTF-16 code units in the supplied snapshot. A diagnostic may mark an insertion point.
public readonly record struct SourceHighlight(int Start, int Length, SourceHighlightKind Kind);
public readonly record struct SourceDiagnostic(int Start, int Length, string Message, bool IsError = false);
// Hover text for a symbol, as a language server reports it, with no documentation link.
public readonly record struct SourceSymbolHover(int Start, int Length, string Title, string Signature, string Description);
/// <param name="Link">Where to read more, or null.</param>
/// <param name="Signature">A declaration to show above the description, or null.</param>
public sealed record SourceDocumentation(string Name, string Description, Uri? Link, string LinkLabel,
    string? Signature = null);
public readonly record struct SourceHover(int Start, int Length, SourceDocumentation Documentation);

/// <summary>
/// Annotations may arrive in any order. For each collection the host ignores out-of-bounds ranges
/// and keeps the earliest non-overlapping ranges, preferring the first entry at a shared start.
/// Zero-length diagnostic insertion points may coexist with a range.
/// </summary>
/// <param name="Highlights">Source syntax highlighting.</param>
/// <param name="Diagnostics">Warnings and errors in the source.</param>
/// <param name="Hovers">Documentation associated with source ranges.</param>
/// <param name="Preview">Optional declarative article tree using HTML-style elements. The host renders it as inert content, not as a web page.</param>
public sealed record SourceAnalysis(IReadOnlyList<SourceHighlight> Highlights, IReadOnlyList<SourceDiagnostic> Diagnostics,
    IReadOnlyList<SourceHover> Hovers, XElement? Preview = null);
