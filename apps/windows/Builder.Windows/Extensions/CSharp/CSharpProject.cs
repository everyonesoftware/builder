using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace Builder.Windows.Extensions;

internal enum CSharpProjectAction { Definition, References, Info, Diagnostics }
internal sealed record CSharpProjectResult(string? Message, CSharpProjectLocation[] Locations);
internal sealed record CSharpProjectLocation(string Path, int Line, int Column, string Label);

internal sealed class CSharpProject : IDisposable
{
    private readonly MSBuildWorkspace _workspace;
    private readonly Solution _solution;

    private CSharpProject(MSBuildWorkspace workspace, Solution solution, string? warning)
    {
        _workspace = workspace;
        _solution = solution;
        Warning = warning;
    }

    internal string? Warning { get; }

    // Trust boundary: call only after the user approves design-time MSBuild evaluation of this graph.
    // No Restore target is requested; existing SDKs, targeting packs and restored assets are required.
    internal static async Task<CSharpProject> OpenAsync(string path, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".csproj" or ".sln" or ".slnx"))
            throw new ArgumentException("Choose a C# project or a .sln/.slnx solution.", nameof(path));

        // Use MSBuildWorkspace's default configuration/platform (no matrix/selector). Request source
        // projects rather than resolving ProjectReference through potentially stale on-disk binaries.
        var workspace = MSBuildWorkspace.Create(new Dictionary<string, string>
        {
            ["SkipCompilerExecution"] = "true",
            ["RunAnalyzers"] = "false",
        });
        workspace.LoadMetadataForReferencedProjects = false;
        try
        {
            if (extension == ".csproj")
                await workspace.OpenProjectAsync(path, cancellationToken: cancellation).ConfigureAwait(false);
            else
                await workspace.OpenSolutionAsync(path, cancellationToken: cancellation).ConfigureAwait(false);

            var solution = workspace.CurrentSolution;
            var warnings = workspace.Diagnostics.Select(d => d.Message).Distinct().ToList();
            if (!solution.Projects.Any(p => p.Language == LanguageNames.CSharp && p.DocumentIds.Count > 0))
                throw new InvalidOperationException(warnings.FirstOrDefault() ?? "No C# source documents were loaded.");

            // Strip project-supplied analyzers/generators before obtaining any compilation or model.
            // MSBuild design-time imports/targets are still trusted code, not sandboxed by this step.
            foreach (var project in solution.Projects)
            {
                if (project.AnalyzerReferences.Count > 0)
                    solution = solution.WithProjectAnalyzerReferences(project.Id, []);
                // Compiler diagnostics can bind XML documentation. Do not open <include> paths.
                if (project.CompilationOptions is CSharpCompilationOptions { XmlReferenceResolver: not null } options)
                    solution = solution.WithProjectCompilationOptions(project.Id, options.WithXmlReferenceResolver(null));
            }

            if (solution.Projects.Where(p => p.FilePath != null).GroupBy(p => p.FilePath!, StringComparer.OrdinalIgnoreCase).Any(g => g.Skip(1).Any()))
                warnings.Insert(0, "Multiple target contexts were loaded. Files shared by multiple contexts cannot be queried directly.");
            cancellation.ThrowIfCancellationRequested();
            return new CSharpProject(workspace, solution, warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings));
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    internal async Task<CSharpProjectResult> QueryAsync(string path, string source, int offset, CSharpProjectAction action, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var documents = _solution.GetDocumentIdsWithFilePath(Path.GetFullPath(path));
        if (documents.Length != 1)
            return new(documents.IsEmpty ? "This file is not in the loaded C# project or solution." : "This file belongs to more than one project or target context. Open a project with an unambiguous document context.", []);

        // A viewer buffer is a snapshot, even for a read-only file. Never substitute disk contents.
        var id = documents[0];
        var solution = _solution.WithDocumentText(id, SourceText.From(source));
        var document = solution.GetDocument(id);
        if (document is null || document.Project.Language != LanguageNames.CSharp)
            return new("This file is not a C# source document.", []);
        var model = await document.GetSemanticModelAsync(cancellation).ConfigureAwait(false);
        if (model is null)
            return new("The compiler could not analyze this document.", []);

        if (action == CSharpProjectAction.Diagnostics)
        {
            var diagnostics = Locations(solution, model.GetDiagnostics(cancellationToken: cancellation)
                .Where(d => d.Severity != DiagnosticSeverity.Hidden && !d.IsSuppressed)
                .Select(d => (d.Location, $"{d.Severity} {d.Id}: {d.GetMessage()}")), cancellation);
            return new(diagnostics.Length == 0 ? "No compiler diagnostics in this document." : null, diagnostics);
        }

        var root = await model.SyntaxTree.GetRootAsync(cancellation).ConfigureAwait(false);
        var symbol = ResolveSymbol(root, model, offset, cancellation);
        if (symbol is null)
            return new("No resolved symbol at this position.", []);
        var label = symbol.ToDisplayString();
        switch (action)
        {
            case CSharpProjectAction.Info:
                return new(label, []);
            case CSharpProjectAction.Definition:
                var definition = await SymbolFinder.FindSourceDefinitionAsync(symbol, solution, cancellation).ConfigureAwait(false) ?? symbol;
                var definitions = Locations(solution, definition.Locations.Select(location => (location, label)), cancellation);
                return new(definitions.Length == 0 ? $"No navigable source definition for {label}." : null, definitions);
            case CSharpProjectAction.References:
                var references = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellation).ConfigureAwait(false);
                var hits = Locations(solution, references.SelectMany(group => group.Locations
                    .Where(reference => !reference.IsCandidateLocation)
                    .Select(reference => (reference.Location, group.Definition.ToDisplayString()))), cancellation);
                return new(hits.Length == 0 ? $"No navigable references to {label}." : null, hits);
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private static ISymbol? ResolveSymbol(SyntaxNode root, SemanticModel model, int offset, CancellationToken cancellation)
    {
        if (offset < 0 || offset > root.FullSpan.End || root.FullSpan.IsEmpty)
            return null;
        var token = root.FindToken(offset);
        if (!token.IsKind(SyntaxKind.IdentifierToken) && offset > 0)
        {
            var previous = root.FindToken(offset - 1);
            if (previous.Span.End == offset && previous.IsKind(SyntaxKind.IdentifierToken))
                token = previous;
        }
        if (!token.IsKind(SyntaxKind.IdentifierToken) || offset < token.SpanStart || offset > token.Span.End)
            return null;

        if (token.Parent is SimpleNameSyntax name && name.Identifier == token)
        {
            SyntaxNode target = name.Parent switch
            {
                MemberAccessExpressionSyntax member when member.Name == name => member,
                MemberBindingExpressionSyntax binding when binding.Name == name => binding,
                _ => name,
            };
            // Bind an invocation rather than guessing among overload candidates at the method name.
            if (target.Parent is InvocationExpressionSyntax call && call.Expression == target)
                return Resolved(model.GetSymbolInfo(call, cancellation).Symbol);
            return Resolved(model.GetAliasInfo(name, cancellation) ?? model.GetSymbolInfo(name, cancellation).Symbol);
        }

        foreach (var node in token.Parent?.AncestorsAndSelf() ?? [])
        {
            var declaration = Resolved(model.GetDeclaredSymbol(node, cancellation));
            if (declaration?.Locations.Any(at => at.SourceTree == model.SyntaxTree && at.SourceSpan.Contains(token.Span)) == true)
                return declaration;
        }
        return null;
    }

    private static ISymbol? Resolved(ISymbol? symbol) => symbol is ITypeSymbol { TypeKind: TypeKind.Error } ? null : symbol;

    private static CSharpProjectLocation[] Locations(Solution solution, IEnumerable<(Location Location, string Label)> items, CancellationToken cancellation)
    {
        var results = new HashSet<CSharpProjectLocation>();
        foreach (var (location, label) in items)
        {
            cancellation.ThrowIfCancellationRequested();
            // Only ordinary documents in the snapshot can be opened by the viewer. Never use a
            // #line mapped or synthetic generated-tree path as a filesystem navigation target.
            if (!location.IsInSource || location.SourceTree is not { } tree ||
                solution.GetDocument(tree)?.FilePath is not { } path || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                continue;
            var start = location.GetLineSpan().StartLinePosition;
            results.Add(new(path, start.Line + 1, start.Character + 1, label));
        }
        return results.OrderBy(hit => hit.Path, StringComparer.OrdinalIgnoreCase).ThenBy(hit => hit.Line)
            .ThenBy(hit => hit.Column).ThenBy(hit => hit.Label, StringComparer.Ordinal).ToArray();
    }

    public void Dispose() => _workspace.Dispose();
}
