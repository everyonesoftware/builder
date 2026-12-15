using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Builder.Windows.Extensions;

internal readonly record struct MarkdownWarning(int Start, int Length, string Message);

internal sealed record MarkdownAnalysis(HighlightSpan[] Highlights, MarkdownWarning[] Warnings, XElement? Preview)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables(new PipeTableOptions { UseGfmRules = true }).UseTaskLists().UseAutoLinks().UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Strikethrough)
        .UseAutoIdentifiers(Markdig.Extensions.AutoIdentifiers.AutoIdentifierOptions.GitHub).EnableTrackTrivia().Build();
    private static readonly Regex IncompleteLink = new(@"\[[^\[\]\r\n]+\]\([^()\r\n]*$", RegexOptions.NonBacktracking);
    private const int MaxPreviewLength = 512 * 1024;
    private const int MaxPreviewNodes = 12_000;

    internal static MarkdownAnalysis Parse(string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var document = Markdig.Markdown.Parse(text, Pipeline);
        List<HighlightSpan> tokens = [];
        List<MarkdownWarning> warnings = [];
        foreach (var item in document.Descendants())
        {
            cancellation.ThrowIfCancellationRequested();
            switch (item)
            {
                case HeadingBlock: Add(item.Span, 0); break;
                case QuoteBlock when item.Span.Start < text.Length:
                    Add(new SourceSpan(item.Span.Start, item.Span.Start), 3); break;
                case ListItemBlock:
                    Add(new SourceSpan(item.Span.Start, Math.Min(item.Span.End, item.Span.Start + 1)), 3); break;
                case ThematicBreakBlock: Add(item.Span, 3); break;
                case LinkInline or AutolinkInline: Add(item.Span, 0); break;
                case CodeInline: Add(item.Span, 2); break;
                case EmphasisInline: Add(item.Span, 1); break;
                case FencedCodeBlock fence:
                    Add(fence.Span, 2);
                    if (fence.ClosingFencedCharCount == 0 && warnings.Count < 2_000)
                        warnings.Add(new(fence.Span.Start, fence.OpeningFencedCharCount, "Code fence is not closed."));
                    break;
                case CodeBlock: Add(item.Span, 2); break;
                case ParagraphBlock paragraph when warnings.Count < 2_000: FindIncompleteLinks(paragraph); break;
            }
        }
        var highlights = new List<HighlightSpan>(tokens.Count);
        foreach (var token in tokens.OrderBy(t => t.Start).ThenByDescending(t => t.Length))
        {
            var start = highlights.Count == 0 ? token.Start : Math.Max(token.Start, highlights[^1].Start + highlights[^1].Length);
            var end = token.Start + token.Length;
            if (start < end) highlights.Add(new(start, end - start, token.Kind));
        }
        XElement? preview = null;
        if (text.Length <= MaxPreviewLength && document.Descendants().Take(MaxPreviewNodes + 1).Count() <= MaxPreviewNodes)
        {
            using var writer = new StringWriter();
            var renderer = new HtmlRenderer(writer);
            Pipeline.Setup(renderer);
            renderer.Render(document);
            writer.Flush();
            // Only Markdig's generated markup is parsed; the input cannot inject HTML.
            try
            {
                var article = XElement.Parse(XmlSafe($"<article>{writer}</article>"), LoadOptions.PreserveWhitespace);
                if (!article.Descendants().Any(element => element.Ancestors().Skip(48).Any())) preview = article;
            }
            catch (XmlException) { /* A preview conversion failure must not discard source analysis. */ }
        }
        return new(highlights.ToArray(), warnings.OrderBy(w => w.Start).ToArray(), preview);

        void Add(SourceSpan span, int kind)
        {
            if (tokens.Count < 250_000 && span.Start >= 0 && span.Start < text.Length && span.End >= span.Start)
                tokens.Add(new(span.Start, Math.Min(span.End, text.Length - 1) - span.Start + 1, kind));
        }

        void FindIncompleteLinks(ParagraphBlock paragraph)
        {
            var range = paragraph.Span;
            if (range.Start < 0 || range.Start >= text.Length) return;
            var end = Math.Min(text.Length, range.End + 1);
            var parsed = (paragraph.Inline?.Descendants() ?? []).Where(node => node is LinkInline or AutolinkInline or CodeInline)
                .Select(node => node.Span).OrderBy(span => span.Start).ToArray();
            var index = 0;
            // The parser can split a failed link across multiple literal nodes. Scan only paragraph lines,
            // and exclude escaped brackets and spans already recognized as links or inline code.
            for (var start = range.Start; start < end && warnings.Count < 2_000;)
            {
                cancellation.ThrowIfCancellationRequested();
                var length = text.AsSpan(start, end - start).IndexOfAny('\r', '\n');
                if (length < 0) length = end - start;
                var line = text.AsSpan(start, length);
                foreach (var match in IncompleteLink.EnumerateMatches(line))
                {
                    var offset = start + match.Index;
                    while (index < parsed.Length && parsed[index].End < offset) index++;
                    if (index < parsed.Length && parsed[index].Start <= offset) continue;
                    var escapes = 0;
                    for (var i = offset - 1; i >= 0 && text[i] == '\\'; i--) escapes++;
                    if (escapes % 2 == 0)
                        warnings.Add(new(offset, match.Length, "Link looks incomplete. Add a closing parenthesis."));
                }
                start += length + 1;
            }
        }
    }

    // Markdig can decode a Markdown entity to a character XML 1.0 does not permit.
    private static string XmlSafe(string markup) => string.Create(markup.Length, markup, static (output, input) =>
    {
        input.AsSpan().CopyTo(output);
        for (var i = 0; i < input.Length; i++)
        {
            if (XmlConvert.IsXmlChar(input[i])) continue;
            if (char.IsHighSurrogate(input[i]) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1])) i++;
            else output[i] = '\uFFFD';
        }
    });
}
