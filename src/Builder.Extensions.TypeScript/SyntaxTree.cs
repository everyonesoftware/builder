using Builder.Extensions.Api;

namespace Builder.Extensions.TypeScript;

// A managed view of the bounded cursor walk. No native node or workspace path escapes parsing.
internal sealed class SyntaxTree(string source)
{
    private readonly List<SyntaxToken> tokens = [];
    internal IReadOnlyList<SyntaxToken> Tokens => tokens;
    internal string Source { get; } = source;

    internal SyntaxToken Add(string type, int start, int end, SyntaxToken? parent)
    {
        var token = new SyntaxToken(type, start, end, parent);
        tokens.Add(token);
        parent?.AddChild(token);
        return token;
    }

    internal string Text(SyntaxToken token) => Source[token.Start..token.End];
}

internal sealed class SyntaxToken(string type, int start, int end, SyntaxToken? parent)
{
    internal string Type { get; } = type;
    internal int Start { get; } = start;
    internal int End { get; } = end;
    internal SyntaxToken? Parent { get; } = parent;
    internal SyntaxToken? Previous { get; private set; }
    internal SyntaxToken? Next { get; private set; }
    private SyntaxToken? firstChild;
    private SyntaxToken? lastChild;

    internal void AddChild(SyntaxToken child)
    {
        child.Previous = lastChild;
        if (lastChild is null) firstChild = child;
        else lastChild.Next = child;
        lastChild = child;
    }

    internal IEnumerable<SyntaxToken> Children()
    {
        for (var child = firstChild; child is not null; child = child.Next)
            if (child.Type != "comment" && child.End > child.Start) yield return child;
    }

    internal SourceHover Hover(SourceDocumentation documentation) =>
        new(Start, End - Start, documentation);
}
