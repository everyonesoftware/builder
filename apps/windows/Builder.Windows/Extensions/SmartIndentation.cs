using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TextDocument = Builder.Core.TextDocument;

namespace Builder.Windows.Extensions;

// Providers run on the typing path, against the current buffer: no I/O, project loading,
// or waiting for analysis. Return only spaces/tabs, or null to keep the default indent.
// ReferenceOffset is the insertion point, or the end of the nearest line with text when inserting on a blank line.
internal readonly record struct IndentationContext(TextDocument Document, int Start, int End, int ReferenceOffset, string DefaultIndent);

internal static class SmartIndentation
{
    private const int MaxSyntaxPrefix = 64 * 1024;
    private const int StyleLookback = 32;

    internal static string? Json(IndentationContext context)
    {
        var prefix = ScopePrefix(context, out var line);
        if (prefix.IsEmpty || prefix[^1] is not ('{' or '[')) return null;
        try
        {
            var utf8 = Encoding.UTF8.GetBytes(prefix.ToString());
            var reader = new Utf8JsonReader(utf8, isFinalBlock: false, state: default);
            while (reader.Read())
                if (reader.BytesConsumed == utf8.Length && reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    return OneLevelDeeper(context, line, defaultSpaces: 2);
        }
        catch (JsonException) { } // A malformed prefix is not enough to identify a scope.
        return null;
    }

    internal static string? MsBuild(IndentationContext context)
    {
        var prefix = ScopePrefix(context, out var line);
        if (prefix.IsEmpty || prefix[^1] != '>') return null;
        const string probeName = "builder-indent-probe";
        const string probe = "<?" + probeName + "?>";
        if (prefix.Contains(probeName, StringComparison.Ordinal)) return null;
        // The probe must be the next XML node, not text inside an attribute, comment or CDATA.
        // Open parent elements can be incomplete; we never need to parse past the probe.
        using var reader = XmlReader.Create(new StringReader(string.Concat(prefix, probe)), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true,
        });
        try
        {
            var justOpened = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction && reader.Name == probeName)
                    return justOpened ? OneLevelDeeper(context, line, defaultSpaces: 2) : null;
                justOpened = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
            }
        }
        catch (XmlException) { } // Leave invalid or incomplete markup to plain auto-indent.
        return null;
    }

    internal static string? CSharp(IndentationContext context)
    {
        var prefix = ScopePrefix(context, out var line);
        if (prefix.IsEmpty || prefix[^1] != '{') return null;
        var root = CSharpSyntaxTree.ParseText(prefix.ToString()).GetRoot();
        var token = root.FindToken(prefix.Length - 1);
        return token.IsKind(SyntaxKind.OpenBraceToken) && token.SpanStart == prefix.Length - 1 &&
            token.Parent is not InterpolationSyntax
            ? OneLevelDeeper(context, line, defaultSpaces: 4) : null;
    }

    private static ReadOnlySpan<char> ScopePrefix(IndentationContext context, out int line)
    {
        line = 0;
        if (context.ReferenceOffset > MaxSyntaxPrefix) return [];
        var (row, column) = context.Document.GetPosition(context.ReferenceOffset);
        line = row;
        var typed = context.Document.GetLine(line)[..column].TrimEnd(" \t");
        return typed.IsEmpty ? [] : context.Document.Text.AsSpan(0, context.Document.GetLineStart(line) + typed.Length);
    }

    private static string OneLevelDeeper(IndentationContext context, int line, int defaultSpaces)
    {
        var indent = context.DefaultIndent;
        if (indent.Contains('\t')) return indent + '\t';
        var spaces = int.MaxValue;
        // Looking only before the reference line keeps the result stable as Enter moves later rows down.
        for (var row = Math.Max(0, line - StyleLookback); row < line; row++)
        {
            var text = context.Document.GetLine(row);
            var trimmed = text.TrimStart(" \t");
            if (trimmed.IsWhiteSpace()) continue;
            var nearby = text[..(text.Length - trimmed.Length)];
            if (nearby.StartsWith(indent, StringComparison.Ordinal) && nearby.Length > indent.Length)
            {
                var step = nearby[indent.Length..];
                if (step[0] == '\t') return indent + '\t';
                if (!step.Contains('\t')) spaces = Math.Min(spaces, step.Length);
            }
            else if (indent.AsSpan().StartsWith(nearby, StringComparison.Ordinal) && nearby.Length < indent.Length)
                spaces = Math.Min(spaces, indent.Length - nearby.Length);
        }
        return indent + new string(' ', spaces <= 8 ? spaces : defaultSpaces);
    }
}
