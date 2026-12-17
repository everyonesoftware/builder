using System.IO;
using System.Runtime.InteropServices;

namespace Builder.Windows.Extensions;

internal readonly record struct PowerShellDefinition(int Start, int Length, int Destination);

internal sealed record PowerShellAnalysis(HighlightSpan[] Highlights, SourceDiagnostic[] Diagnostics, PowerShellDefinition[] Definitions)
{
    internal const int MaxSourceLength = 512 * 1024;
    private const int MaxNodes = 200_000;
    private const int MaxDiagnostics = 100;
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "param", "dynamicparam", "begin", "process", "end", "clean", "if", "elseif", "else", "switch", "foreach",
        "for", "while", "do", "until", "function", "filter", "workflow", "break", "continue", "throw", "return",
        "exit", "trap", "try", "catch", "finally", "data", "inlinescript", "parallel", "sequence", "class", "enum"
    };

    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".ps1" or ".psm1" or ".psd1";

    internal static PowerShellAnalysis? Parse(string source)
    {
        if (source.Length > MaxSourceLength) return null;
        var parser = Native.ts_parser_new();
        if (parser == 0) return null;
        try
        {
            if (!Native.ts_parser_set_language(parser, Native.tree_sitter_powershell())) return null;
            // Tree-sitter takes byte lengths/offsets even in UTF-16LE mode. Normalize lone CR
            // to LF for the grammar without changing any original source offset.
            var tree = Native.ts_parser_parse_string_encoding(parser, 0, NormalizeLineEndings(source), (uint)source.Length * 2, 1);
            if (tree == 0) return null;
            try { return ReadTree(Native.ts_tree_root_node(tree), source); }
            finally { Native.ts_tree_delete(tree); }
        }
        finally { Native.ts_parser_delete(parser); }
    }

    private static PowerShellAnalysis? ReadTree(Native.Node root, string source)
    {
        List<HighlightSpan> colors = [];
        List<SourceDiagnostic> diagnostics = [];
        Dictionary<string, int?> declarations = new(StringComparer.OrdinalIgnoreCase);
        List<(int Start, int Length, string Name)> calls = [];
        var cursor = Native.ts_tree_cursor_new(root);
        var paintedUntil = 0;
        var visited = 0;
        var depth = 0;
        try
        {
            do
            {
                if (++visited > MaxNodes) return null;
                var node = Native.ts_tree_cursor_current_node(ref cursor);
                var start = (int)(Native.ts_node_start_byte(node) / 2);
                var end = (int)(Native.ts_node_end_byte(node) / 2);
                if (start > end || end > source.Length) return null;
                var type = Marshal.PtrToStringAnsi(Native.ts_node_type(node)) ?? "";
                var missing = Native.ts_node_is_missing(node);
                if (missing || type == "ERROR") AddDiagnostic(start, missing ? "Incomplete PowerShell syntax." : "Unexpected PowerShell syntax.");
                if (!missing && end > start)
                {
                    if (start >= paintedUntil && Kind(type) is { } kind)
                    {
                        colors.Add(new(start, end - start, kind));
                        paintedUntil = end;
                    }
                    if (type == "function_name")
                    {
                        var name = source.AsSpan(start, end - start);
                        var qualifier = name.LastIndexOf(':');
                        var unqualified = name[(qualifier + 1)..];
                        if (IsStaticName(unqualified))
                        {
                            // program → statement_list → function_statement → function_name.
                            // Scoped and nested declarations are not jump targets, but can shadow one.
                            var key = unqualified.ToString();
                            if (!declarations.TryAdd(key, depth == 3 && qualifier < 0 ? start : null)) declarations[key] = null;
                        }
                    }
                    else if (type == "command_name" && IsStaticName(source.AsSpan(start, end - start)))
                        calls.Add((start, end - start, source[start..end]));
                }
                if (Native.ts_tree_cursor_goto_first_child(ref cursor)) { depth++; continue; }
                while (!Native.ts_tree_cursor_goto_next_sibling(ref cursor))
                {
                    if (!Native.ts_tree_cursor_goto_parent(ref cursor)) goto Finished;
                    depth--;
                }
            } while (true);
        }
        finally { Native.ts_tree_cursor_delete(ref cursor); }

        Finished:
        // The grammar can recover a comment-only file as an error node around intact comments.
        var colorIndex = 0;
        var distinctDiagnostics = diagnostics.OrderBy(d => d.Start).DistinctBy(d => d.Start).Where(diagnostic =>
        {
            while (colorIndex < colors.Count && colors[colorIndex].Start + colors[colorIndex].Length <= diagnostic.Start) colorIndex++;
            return colorIndex == colors.Count || colors[colorIndex].Kind != 2 || colors[colorIndex].Start > diagnostic.Start;
        });
        return new([.. colors], [.. distinctDiagnostics],
            [.. calls.Where(call => declarations.GetValueOrDefault(call.Name) is not null)
                     .Select(call => new PowerShellDefinition(call.Start, call.Length, declarations[call.Name]!.Value))]);

        void AddDiagnostic(int start, string message)
        {
            if (diagnostics.Count >= MaxDiagnostics) return;
            // Anchor missing tokens on a visible scalar, including at EOF.
            if (start == source.Length || char.IsWhiteSpace(source[start]))
            {
                do { start--; } while (start >= 0 && char.IsWhiteSpace(source[start]));
            }
            if (start < 0) return;
            if (char.IsLowSurrogate(source[start]) && start > 0 && char.IsHighSurrogate(source[start - 1])) start--;
            var length = char.IsHighSurrogate(source[start]) && start + 1 < source.Length && char.IsLowSurrogate(source[start + 1]) ? 2 : 1;
            diagnostics.Add(new(start, length, message, IsError: true));
        }
    }

    private static string NormalizeLineEndings(string source)
    {
        char[]? normalized = null;
        for (var i = source.IndexOf('\r'); i >= 0; i = source.IndexOf('\r', i + 1))
            if (i + 1 == source.Length || source[i + 1] != '\n') (normalized ??= source.ToCharArray())[i] = '\n';
        return normalized is null ? source : new(normalized);
    }

    private static bool IsStaticName(ReadOnlySpan<char> name)
    {
        if (name.Length is 0 or > 256 || !char.IsLetter(name[0])) return false;
        foreach (var c in name)
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_')) return false;
        return true;
    }

    private static int? Kind(string type) => type switch
    {
        "comment" => 2,
        "string_literal" or "expandable_string_literal" or "verbatim_string_characters" or
            "expandable_here_string_literal" or "verbatim_here_string_characters" => 1,
        "variable" or "command_parameter" or "command_name" or "function_name" or "type_spec" or "integer_literal" or "real_literal" => 3,
        _ when Keywords.Contains(type) => 0,
        _ => null
    };

    private static class Native
    {
        private const string Library = "Builder.PowerShell.Native.dll";
        private static readonly Lazy<nint> ParserModule = new(LoadParser);

        static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) =>
            name == Library ? ParserModule.Value : 0);

        private static nint LoadParser()
        {
            const uint SearchDllLoadDirectory = 0x100;
            const uint SearchSystem32 = 0x800;
            var module = LoadLibraryExW(Path.Combine(AppContext.BaseDirectory, Library), 0,
                SearchDllLoadDirectory | SearchSystem32);
            // Returning zero here would retry the default loader, including untrusted search paths.
            return module != 0 ? module : throw new DllNotFoundException(Library);
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint LoadLibraryExW(string path, nint file, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        internal struct Node { private uint c0, c1, c2, c3; private nint id, tree; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct Cursor { private nint tree, id; private uint c0, c1, c2; }

        [DllImport(Library)] internal static extern nint tree_sitter_powershell();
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
