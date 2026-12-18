using System.IO;
using System.Runtime.InteropServices;
using Cursor = Builder.Windows.Extensions.NativeGrammarLibrary.Cursor;
using Node = Builder.Windows.Extensions.NativeGrammarLibrary.Node;

namespace Builder.Windows.Extensions;

internal enum WebScriptGrammar { JavaScript, TypeScript, Tsx }

internal sealed record WebScriptAnalysis(HighlightSpan[] Highlights, SourceDiagnostic[] Diagnostics)
{
    internal const int MaxSourceLength = 512 * 1024;
    private const int MaxNodes = 200_000;
    private const int MaxDiagnostics = 100;
    private const int Utf16LittleEndian = 1;

    internal static WebScriptGrammar? GrammarFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" or ".jsx" or ".mjs" or ".cjs" => WebScriptGrammar.JavaScript,
        ".ts" or ".mts" or ".cts" => WebScriptGrammar.TypeScript,
        ".tsx" => WebScriptGrammar.Tsx,
        _ => null
    };

    internal static WebScriptAnalysis? Parse(string source, WebScriptGrammar grammar)
    {
        if (source.Length > MaxSourceLength) return null;
        NativeGrammarLibrary.EnsureResolver();
        var language = grammar switch
        {
            WebScriptGrammar.JavaScript => Native.tree_sitter_javascript(),
            WebScriptGrammar.TypeScript => Native.tree_sitter_typescript(),
            WebScriptGrammar.Tsx => Native.tree_sitter_tsx(),
            _ => 0
        };
        if (language == 0) return null;
        var parser = Native.ts_parser_new();
        if (parser == 0) return null;
        try
        {
            if (!Native.ts_parser_set_language(parser, language)) return null;
            // Match viewport line breaks for lone CR without changing any UTF-16 offsets.
            var input = NativeGrammarLibrary.NormalizeLineEndings(source);
            var tree = Native.ts_parser_parse_string_encoding(parser, 0, input, (uint)input.Length * 2, Utf16LittleEndian);
            if (tree == 0) return null;
            try { return ReadTree(Native.ts_tree_root_node(tree), source); }
            finally { Native.ts_tree_delete(tree); }
        }
        finally { Native.ts_parser_delete(parser); }
    }

    private static WebScriptAnalysis? ReadTree(Node root, string source)
    {
        List<HighlightSpan> highlights = [];
        List<SourceDiagnostic> diagnostics = [];
        Stack<bool> jsxParents = new();
        var cursor = Native.ts_tree_cursor_new(root);
        var visited = 0;
        var paintedUntil = 0;
        try
        {
            while (true)
            {
                if (++visited > MaxNodes) return null;
                var node = Native.ts_tree_cursor_current_node(ref cursor);
                var start = (int)(Native.ts_node_start_byte(node) / 2);
                var end = (int)(Native.ts_node_end_byte(node) / 2);
                if (start > end || end > source.Length) return null;
                var type = Marshal.PtrToStringAnsi(Native.ts_node_type(node));
                var missing = Native.ts_node_is_missing(node);
                if (missing || type == "ERROR")
                    AddDiagnostic(start, missing ? "Incomplete syntax." : "Unexpected syntax.");
                var inJsxTag = jsxParents.TryPeek(out var parent) && parent;
                if (!missing && end > start && start >= paintedUntil && Kind(type, inJsxTag) is { } kind)
                {
                    highlights.Add(new(start, end - start, kind));
                    paintedUntil = end;
                }
                if (Native.ts_tree_cursor_goto_first_child(ref cursor))
                {
                    jsxParents.Push(type is "jsx_opening_element" or "jsx_closing_element" or "jsx_self_closing_element" or "jsx_attribute");
                    continue;
                }
                while (!Native.ts_tree_cursor_goto_next_sibling(ref cursor))
                {
                    if (!Native.ts_tree_cursor_goto_parent(ref cursor))
                        return new([.. highlights], [.. diagnostics.OrderBy(d => d.Start).DistinctBy(d => d.Start)]);
                    jsxParents.Pop();
                }
            }
        }
        finally { Native.ts_tree_cursor_delete(ref cursor); }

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

    private static int? Kind(string? type, bool inJsxTag) => type switch
    {
        "identifier" or "property_identifier" or "member_expression" or "jsx_namespace_name" or
            "<" or ">" or "</" or "/>" when inJsxTag => 3,
        "comment" or "hash_bang_line" => 2,
        "string" or "string_fragment" or "escape_sequence" or "regex" or "`" or "jsx_text" or "html_character_reference" => 1,
        "number" or "true" or "false" or "null" or "undefined" or "type_identifier" or "predefined_type" => 3,
        "abstract" or "as" or "async" or "await" or "break" or "case" or "catch" or "class" or "const" or
        "continue" or "debugger" or "declare" or "default" or "delete" or "do" or "else" or "enum" or "export" or
        "extends" or "finally" or "for" or "from" or "function" or "get" or "if" or "implements" or "import" or
        "in" or "infer" or "instanceof" or "interface" or "keyof" or "let" or "namespace" or "new" or "of" or
        "override" or "private" or "protected" or "public" or "readonly" or "return" or "satisfies" or "set" or
        "static" or "super" or "switch" or "this" or "throw" or "try" or "type" or "typeof" or "using" or
        "var" or "void" or "while" or "with" or "yield" => 0,
        _ => null
    };

    private static class Native
    {
        private const string Library = NativeGrammarLibrary.WebScript;
        [DllImport(Library)] internal static extern nint tree_sitter_javascript();
        [DllImport(Library)] internal static extern nint tree_sitter_typescript();
        [DllImport(Library)] internal static extern nint tree_sitter_tsx();
        [DllImport(Library)] internal static extern nint ts_parser_new();
        [DllImport(Library)] internal static extern void ts_parser_delete(nint parser);
        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool ts_parser_set_language(nint parser, nint language);
        [DllImport(Library, CharSet = CharSet.Unicode)]
        internal static extern nint ts_parser_parse_string_encoding(nint parser, nint oldTree, string source, uint length, int encoding);
        [DllImport(Library)] internal static extern void ts_tree_delete(nint tree);
        [DllImport(Library)] internal static extern Node ts_tree_root_node(nint tree);
        [DllImport(Library)] internal static extern uint ts_node_start_byte(Node node);
        [DllImport(Library)] internal static extern uint ts_node_end_byte(Node node);
        [DllImport(Library)] internal static extern nint ts_node_type(Node node);
        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool ts_node_is_missing(Node node);
        [DllImport(Library)] internal static extern Cursor ts_tree_cursor_new(Node node);
        [DllImport(Library)] internal static extern void ts_tree_cursor_delete(ref Cursor cursor);
        [DllImport(Library)] internal static extern Node ts_tree_cursor_current_node(ref Cursor cursor);
        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool ts_tree_cursor_goto_first_child(ref Cursor cursor);
        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool ts_tree_cursor_goto_next_sibling(ref Cursor cursor);
        [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool ts_tree_cursor_goto_parent(ref Cursor cursor);
    }
}
