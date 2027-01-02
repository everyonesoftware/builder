using System.IO;
using System.Runtime.InteropServices;
using Builder.Extensions.Api;

namespace Builder.Extensions.TypeScript;

internal enum WebScriptGrammar { JavaScript, TypeScript, Tsx }

internal static class WebScriptAnalysis
{
    internal static WebScriptGrammar? GrammarFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" or ".jsx" or ".mjs" or ".cjs" => WebScriptGrammar.JavaScript,
        ".ts" or ".mts" or ".cts" => WebScriptGrammar.TypeScript,
        ".tsx" => WebScriptGrammar.Tsx,
        _ => null
    };

    internal static SyntaxAnalysis? Parse(string source, WebScriptGrammar grammar)
    {
        if (source.Length > TreeSitterSyntax.MaxSourceLength) return null;
        NativeGrammarLibrary.EnsureResolver();
        var language = grammar switch
        {
            WebScriptGrammar.JavaScript => Native.tree_sitter_javascript(),
            WebScriptGrammar.TypeScript => Native.tree_sitter_typescript(),
            WebScriptGrammar.Tsx => Native.tree_sitter_tsx(),
            _ => 0
        };
        return TreeSitterSyntax.Parse(source, language, Kind, normalizeLoneCarriageReturns: true, WebScriptHover.Find);
    }

    // The kinds whose colors the editor has always given these tokens.
    private static SourceHighlightKind? Kind(string? type, string? parent) => type switch
    {
        "identifier" or "property_identifier" or "member_expression" or "jsx_namespace_name" or
            "<" or ">" or "</" or "/>" when parent is "jsx_opening_element" or "jsx_closing_element" or
            "jsx_self_closing_element" or "jsx_attribute" => SourceHighlightKind.Alias,
        "comment" or "hash_bang_line" => SourceHighlightKind.PlainValue,
        "string" or "string_fragment" or "escape_sequence" or "regex" or "`" or "jsx_text" or "html_character_reference" => SourceHighlightKind.QuotedValue,
        "number" or "true" or "false" or "null" or "undefined" or "type_identifier" or "predefined_type" => SourceHighlightKind.Alias,
        "abstract" or "as" or "async" or "await" or "break" or "case" or "catch" or "class" or "const" or
        "continue" or "debugger" or "declare" or "default" or "delete" or "do" or "else" or "enum" or "export" or
        "extends" or "finally" or "for" or "from" or "function" or "get" or "if" or "implements" or "import" or
        "in" or "infer" or "instanceof" or "interface" or "keyof" or "let" or "namespace" or "new" or "of" or
        "override" or "private" or "protected" or "public" or "readonly" or "return" or "satisfies" or "set" or
        "static" or "super" or "switch" or "this" or "throw" or "try" or "type" or "typeof" or "using" or
        "var" or "void" or "while" or "with" or "yield" => SourceHighlightKind.Key,
        _ => null
    };

    private static class Native
    {
        private const string Library = NativeGrammarLibrary.WebScript;
        [DllImport(Library)] internal static extern nint tree_sitter_javascript();
        [DllImport(Library)] internal static extern nint tree_sitter_typescript();
        [DllImport(Library)] internal static extern nint tree_sitter_tsx();
    }
}
