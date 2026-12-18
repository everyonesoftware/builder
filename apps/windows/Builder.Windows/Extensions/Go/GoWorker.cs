using System.IO;
using System.Runtime.InteropServices;

namespace Builder.Windows.Extensions;

internal static class GoWorker
{
    internal const string Argument = "--go-analysis";

    internal static bool Supports(string path) => Path.GetExtension(path).Equals(".go", StringComparison.OrdinalIgnoreCase);

    internal static Task<SyntaxAnalysis?> AnalyzeAsync(string source, CancellationToken cancellation) =>
        SyntaxWorker.AnalyzeAsync<string, SyntaxAnalysis>(Argument, source, cancellation);

    internal static Task<int> RunAsync(Stream input, Stream output) =>
        SyntaxWorker.RunAsync<string, SyntaxAnalysis>(input, output, TreeSitterSyntax.MaxSourceLength * 6 + 2, Parse);

    private static SyntaxAnalysis? Parse(string source)
    {
        if (source.Length > TreeSitterSyntax.MaxSourceLength) return null;
        NativeGrammarLibrary.EnsureResolver();
        return TreeSitterSyntax.Parse(source, tree_sitter_go(), Kind, normalizeLoneCarriageReturns: false);
    }

    private static int? Kind(string? type, string? parent) => type switch
    {
        "comment" => 2,
        "interpreted_string_literal" or "raw_string_literal" or "rune_literal" => 1,
        "int_literal" or "float_literal" or "imaginary_literal" or "true" or "false" or "nil" or "iota" or "type_identifier" => 3,
        "identifier" when parent == "function_declaration" => 3,
        "field_identifier" when parent == "method_declaration" => 3,
        "break" or "case" or "chan" or "const" or "continue" or "default" or "defer" or "else" or "fallthrough" or "for" or
        "func" or "go" or "goto" or "if" or "import" or "interface" or "map" or "package" or "range" or "return" or
        "select" or "struct" or "switch" or "type" or "var" => 0,
        _ => null
    };

    [DllImport(NativeGrammarLibrary.Go)] private static extern nint tree_sitter_go();
}
