using System.Globalization;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Builder.Windows.Extensions;

internal sealed record CSharpAnalysis(HighlightSpan[] Highlights, SourceDiagnostic[] Diagnostics)
{
    internal const int MaxSourceLength = 1024 * 1024;
    private const int MaxHighlights = 250_000;
    private const int MaxDiagnostics = 100;

    internal static bool Supports(string path) => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    internal static CSharpAnalysis Parse(string source, CancellationToken cancellation)
    {
        // A syntax tree does not load projects, references, analyzers, or generators.
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: cancellation);
        var root = tree.GetRoot(cancellation);
        var highlights = new List<HighlightSpan>();
        foreach (var token in root.DescendantTokens())
        {
            cancellation.ThrowIfCancellationRequested();
            AddTrivia(token.LeadingTrivia);
            if (token.Span.Length > 0 && HighlightKind(token) is { } kind)
                AddHighlight(token.SpanStart, token.Span.Length, kind);
            AddTrivia(token.TrailingTrivia);
            if (highlights.Count == MaxHighlights) break;
        }

        var diagnostics = new List<SourceDiagnostic>();
        foreach (var diagnostic in tree.GetDiagnostics(cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            if (diagnostic.Severity is not (DiagnosticSeverity.Error or DiagnosticSeverity.Warning) || !diagnostic.Location.IsInSource) continue;
            var span = diagnostic.Location.SourceSpan;
            var start = span.Start;
            var length = span.Length;
            if (length == 0)
            {
                // Missing tokens have no glyph. Mark the next visible character, or
                // the last character of the preceding token at end of line/file.
                if (start >= source.Length || char.IsWhiteSpace(source[start]))
                    while (start > 0 && char.IsWhiteSpace(source[--start])) cancellation.ThrowIfCancellationRequested();
                if (start >= source.Length || char.IsWhiteSpace(source[start])) continue;
                if (start > 0 && char.IsLowSurrogate(source[start]) && char.IsHighSurrogate(source[start - 1])) start--;
                length = char.IsHighSurrogate(source[start]) && start + 1 < source.Length && char.IsLowSurrogate(source[start + 1]) ? 2 : 1;
            }
            diagnostics.Add(new(start, length, $"{diagnostic.Id}: {diagnostic.GetMessage(CultureInfo.CurrentUICulture)}"));
            if (diagnostics.Count == MaxDiagnostics) break;
        }

        // Merge intersecting ranges for the viewport without hiding the individual messages.
        var ordered = diagnostics.OrderBy(d => d.Start).ThenByDescending(d => d.Length).ToArray();
        var visibleDiagnostics = new List<SourceDiagnostic>(ordered.Length);
        for (var index = 0; index < ordered.Length;)
        {
            var first = ordered[index++];
            var end = first.Start + first.Length;
            if (index == ordered.Length || ordered[index].Start >= end)
            {
                visibleDiagnostics.Add(first);
                continue;
            }
            var messages = new List<string> { first.Message };
            while (index < ordered.Length && ordered[index].Start < end)
            {
                var next = ordered[index++];
                end = Math.Max(end, next.Start + next.Length);
                if (!messages.Contains(next.Message)) messages.Add(next.Message);
            }
            visibleDiagnostics.Add(new(first.Start, end - first.Start, string.Join('\n', messages)));
        }
        return new(highlights.ToArray(), visibleDiagnostics.ToArray());

        void AddHighlight(int start, int length, int kind)
        {
            if (length > 0 && highlights.Count < MaxHighlights) highlights.Add(new(start, length, kind));
        }

        void AddTrivia(SyntaxTriviaList triviaList)
        {
            foreach (var trivia in triviaList)
            {
                cancellation.ThrowIfCancellationRequested();
                var kind = trivia.Kind() switch
                {
                    SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                    SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia => 2,
                    SyntaxKind.DisabledTextTrivia => 4,
                    _ when trivia.IsDirective => 3,
                    _ => -1
                };
                if (kind >= 0) AddHighlight(trivia.SpanStart, trivia.Span.Length, kind);
            }
        }
    }

    private static int? HighlightKind(SyntaxToken token) => token.Kind() switch
    {
        SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.CharacterLiteralToken or
        SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
        SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken or
        SyntaxKind.InterpolatedStringStartToken or SyntaxKind.InterpolatedVerbatimStringStartToken or
        SyntaxKind.InterpolatedSingleLineRawStringStartToken or SyntaxKind.InterpolatedMultiLineRawStringStartToken or
        SyntaxKind.InterpolatedStringTextToken or SyntaxKind.InterpolatedStringEndToken or SyntaxKind.InterpolatedRawStringEndToken => 1,
        SyntaxKind.NumericLiteralToken => 3,
        SyntaxKind.IdentifierToken when token.Parent is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax => 3,
        var kind when SyntaxFacts.IsKeywordKind(kind) || SyntaxFacts.IsContextualKeyword(kind) => 0,
        _ => null
    };
}
