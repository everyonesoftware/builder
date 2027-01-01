using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Builder.Extensions.CSharp;

internal static class CSharpIndentation
{
    // Whether the text ends with a brace that opens a block, not one inside a string or comment.
    internal static bool OpensBlock(string prefix)
    {
        if (!prefix.EndsWith('{')) return false;
        var root = CSharpSyntaxTree.ParseText(prefix).GetRoot();
        var token = root.FindToken(prefix.Length - 1);
        return token.IsKind(SyntaxKind.OpenBraceToken) && token.SpanStart == prefix.Length - 1 &&
            token.Parent is not InterpolationSyntax;
    }
}
