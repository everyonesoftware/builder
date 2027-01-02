using System.Runtime.InteropServices;
using Builder.Extensions.Api;
using Cursor = Builder.Extensions.TypeScript.NativeGrammarLibrary.Cursor;
using Node = Builder.Extensions.TypeScript.NativeGrammarLibrary.Node;

namespace Builder.Extensions.TypeScript;

internal sealed record SyntaxAnalysis(SourceHighlight[] Highlights, SourceDiagnostic[] Diagnostics,
    SourceHover[] Hovers);

// The WebScript bundle supplies the Tree-sitter runtime. Individual grammars can
// come from that bundle or a grammar-only DLL with a compatible language ABI.
internal static class TreeSitterSyntax
{
    internal const int MaxSourceLength = 512 * 1024;
    private const int MaxNodes = 200_000;
    private const int MaxDiagnostics = 100;
    private const int Utf16LittleEndian = 1;
    private const string Runtime = NativeGrammarLibrary.WebScript;

    internal static SyntaxAnalysis? Parse(string source, nint language, Func<string?, string?, SourceHighlightKind?> highlight,
        bool normalizeLoneCarriageReturns, Func<SyntaxTree, IEnumerable<SourceHover>> document)
    {
        if (language == 0 || source.Length > MaxSourceLength) return null;
        var parser = ts_parser_new();
        if (parser == 0) return null;
        try
        {
            if (!ts_parser_set_language(parser, language)) return null;
            // Newline handling belongs to the grammar, not the viewport. Go, for example,
            // allows a literal carriage return inside an interpreted string.
            var input = normalizeLoneCarriageReturns ? NativeGrammarLibrary.NormalizeLineEndings(source) : source;
            var tree = ts_parser_parse_string_encoding(parser, 0, input, (uint)input.Length * 2, Utf16LittleEndian);
            if (tree == 0) return null;
            try { return ReadTree(ts_tree_root_node(tree), source, highlight, document); }
            finally { ts_tree_delete(tree); }
        }
        finally { ts_parser_delete(parser); }
    }

    private static SyntaxAnalysis? ReadTree(Node root, string source, Func<string?, string?, SourceHighlightKind?> highlight,
        Func<SyntaxTree, IEnumerable<SourceHover>> document)
    {
        List<SourceHighlight> highlights = [];
        List<SourceDiagnostic> diagnostics = [];
        var syntax = new SyntaxTree(source);
        SyntaxToken? parent = null;
        var cursor = ts_tree_cursor_new(root);
        var visited = 0;
        var paintedUntil = 0;
        try
        {
            while (true)
            {
                if (++visited > MaxNodes) return null;
                var node = ts_tree_cursor_current_node(ref cursor);
                var start = (int)(ts_node_start_byte(node) / 2);
                var end = (int)(ts_node_end_byte(node) / 2);
                if (start > end || end > source.Length) return null;
                var type = Marshal.PtrToStringAnsi(ts_node_type(node)) ?? "";
                var missing = ts_node_is_missing(node);
                if (missing || type == "ERROR")
                    AddDiagnostic(start, missing ? "Incomplete syntax." : "Unexpected syntax.");
                var token = syntax.Add(type, start, end, parent);
                if (!missing && end > start && start >= paintedUntil && highlight(type, parent?.Type) is { } kind)
                {
                    highlights.Add(new(start, end - start, kind));
                    paintedUntil = end;
                }
                if (ts_tree_cursor_goto_first_child(ref cursor))
                {
                    parent = token;
                    continue;
                }
                while (!ts_tree_cursor_goto_next_sibling(ref cursor))
                {
                    if (!ts_tree_cursor_goto_parent(ref cursor))
                        return new([.. highlights], [.. diagnostics.OrderBy(d => d.Start).DistinctBy(d => d.Start)],
                            [.. document(syntax).Where(span => span.Length > 0).Take(2048)
                                .OrderBy(span => span.Start).DistinctBy(span => span.Start)]);
                    parent = parent?.Parent;
                }
            }
        }
        finally { ts_tree_cursor_delete(ref cursor); }

        void AddDiagnostic(int start, string message)
        {
            if (diagnostics.Count >= MaxDiagnostics) return;
            // Use one visible scalar even when the grammar inserts a zero-width token at EOF.
            while (start >= 0 && (start == source.Length || char.IsWhiteSpace(source[start]))) start--;
            if (start < 0) return;
            if (char.IsLowSurrogate(source[start]) && start > 0 && char.IsHighSurrogate(source[start - 1])) start--;
            var length = char.IsHighSurrogate(source[start]) && start + 1 < source.Length && char.IsLowSurrogate(source[start + 1]) ? 2 : 1;
            diagnostics.Add(new(start, length, message, IsError: true));
        }
    }

    [DllImport(Runtime)] private static extern nint ts_parser_new();
    [DllImport(Runtime)] private static extern void ts_parser_delete(nint parser);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ts_parser_set_language(nint parser, nint language);
    [DllImport(Runtime, CharSet = CharSet.Unicode)]
    private static extern nint ts_parser_parse_string_encoding(nint parser, nint oldTree, string source, uint length, int encoding);
    [DllImport(Runtime)] private static extern void ts_tree_delete(nint tree);
    [DllImport(Runtime)] private static extern Node ts_tree_root_node(nint tree);
    [DllImport(Runtime)] private static extern uint ts_node_start_byte(Node node);
    [DllImport(Runtime)] private static extern uint ts_node_end_byte(Node node);
    [DllImport(Runtime)] private static extern nint ts_node_type(Node node);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ts_node_is_missing(Node node);
    [DllImport(Runtime)] private static extern Cursor ts_tree_cursor_new(Node node);
    [DllImport(Runtime)] private static extern void ts_tree_cursor_delete(ref Cursor cursor);
    [DllImport(Runtime)] private static extern Node ts_tree_cursor_current_node(ref Cursor cursor);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ts_tree_cursor_goto_first_child(ref Cursor cursor);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ts_tree_cursor_goto_next_sibling(ref Cursor cursor);
    [DllImport(Runtime)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool ts_tree_cursor_goto_parent(ref Cursor cursor);
}
