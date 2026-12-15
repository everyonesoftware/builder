using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Xml.Linq;

namespace Builder.Windows.Extensions;

internal static class MarkdownPreviewDocument
{
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas");

    internal static FlowDocument Create(XElement article)
    {
        var result = new FlowDocument { PagePadding = new Thickness(24, 16, 24, 24), FontSize = 15, ColumnWidth = double.PositiveInfinity };
        var anchors = new Dictionary<string, FrameworkContentElement>(StringComparer.Ordinal);
        AddBlocks(result.Blocks, article);
        return result;

        void AddBlocks(BlockCollection target, XElement parent)
        {
            Paragraph? overflow = null;
            foreach (var node in parent.Nodes())
            {
                if (node is XElement element && BlockFor(element) is { } block)
                {
                    target.Add(block);
                    overflow = null;
                    continue;
                }
                if (overflow is null && node is XText text && string.IsNullOrWhiteSpace(text.Value)) continue;
                if (ToInline(node) is not { } inline) continue;
                if (overflow is null) target.Add(overflow = new Paragraph());
                overflow.Inlines.Add(inline);
            }
        }

        Block? BlockFor(XElement element)
        {
            var tag = element.Name.LocalName;
            switch (tag)
            {
                case "p": return ParagraphFor(element);
                case "h1": case "h2": case "h3": case "h4": case "h5": case "h6":
                    var heading = ParagraphFor(element);
                    heading.FontSize = tag switch { "h1" => 30, "h2" => 24, "h3" => 20, _ => 16 };
                    heading.FontWeight = FontWeights.SemiBold;
                    heading.Margin = new Thickness(0, 12, 0, 12);
                    if (tag is "h1" or "h2") SetBorder(heading, new Thickness(0, 0, 0, 1));
                    if ((string?)element.Attribute("id") is { } id) anchors.TryAdd(id, heading);
                    return heading;
                case "pre":
                    var code = new Paragraph(new Run(element.Value.TrimEnd('\n'))) { FontFamily = CodeFont, FontSize = 13, Padding = new Thickness(12) };
                    SetCodeBackground(code);
                    return code;
                case "blockquote":
                    var quote = new Section { Padding = new Thickness(12, 0, 0, 0), Margin = new Thickness(0, 8, 0, 8) };
                    SetBorder(quote, new Thickness(3, 0, 0, 0));
                    AddBlocks(quote.Blocks, element);
                    return quote;
                case "hr":
                    var rule = new Paragraph { Margin = new Thickness(0, 8, 0, 8), LineHeight = 1 };
                    SetBorder(rule, new Thickness(0, 0, 0, 1));
                    return rule;
                case "ul": case "ol":
                    var list = new List { MarkerStyle = tag == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
                    if (int.TryParse((string?)element.Attribute("start"), out var start) && start > 0) list.StartIndex = start;
                    var items = element.Elements("li").ToArray();
                    if (items.Length > 0 && items.All(item => item.Elements("input").Any() || item.Elements("p").Any(p => p.Elements("input").Any())))
                        list.MarkerStyle = TextMarkerStyle.None;
                    foreach (var item in items)
                    {
                        var entry = new ListItem();
                        AddBlocks(entry.Blocks, item);
                        list.ListItems.Add(entry);
                    }
                    return list;
                case "table":
                    var table = new Table { CellSpacing = 0 };
                    foreach (var groupNode in element.Elements())
                    {
                        var group = new TableRowGroup();
                        table.RowGroups.Add(group);
                        foreach (var rowNode in groupNode.Elements("tr"))
                        {
                            var row = new TableRow();
                            group.Rows.Add(row);
                            foreach (var cellNode in rowNode.Elements())
                            {
                                var paragraph = ParagraphFor(cellNode);
                                paragraph.Margin = new Thickness(0);
                                if (cellNode.Name == "th") paragraph.FontWeight = FontWeights.SemiBold;
                                paragraph.TextAlignment = ((string?)cellNode.Attribute("style"))?.TrimEnd(';') switch
                                {
                                    "text-align: center" or "text-align:center" => TextAlignment.Center,
                                    "text-align: right" or "text-align:right" => TextAlignment.Right,
                                    _ => TextAlignment.Left
                                };
                                var cell = new TableCell(paragraph) { Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(0.5) };
                                cell.SetResourceReference(TableCell.BorderBrushProperty, SystemColors.InactiveBorderBrushKey);
                                row.Cells.Add(cell);
                            }
                        }
                    }
                    return table;
                default: return null;
            }
        }

        Paragraph ParagraphFor(XElement element)
        {
            var paragraph = new Paragraph();
            CopyInlines(paragraph.Inlines, element);
            return paragraph;
        }

        void CopyInlines(InlineCollection target, XElement parent)
        {
            foreach (var node in parent.Nodes())
                if (ToInline(node) is { } inline) target.Add(inline);
        }

        Inline? ToInline(XNode node)
        {
            if (node is XText text) return new Run(text.Value.Replace('\n', ' '));
            if (node is not XElement element) return null;
            switch (element.Name.LocalName)
            {
                case "br": return new LineBreak();
                case "input":
                    var marker = element.Attribute("checked") is null ? "☐" : "☑";
                    return new Run(element.NextNode is XText next && next.Value.Length > 0 && char.IsWhiteSpace(next.Value[0]) ? marker : marker + " ");
                case "img": return new Run((string?)element.Attribute("alt") ?? "") { FontStyle = FontStyles.Italic };
                case "code":
                    var code = new Run(element.Value) { FontFamily = CodeFont };
                    SetCodeBackground(code);
                    return code;
                case "a":
                    var href = (string?)element.Attribute("href");
                    if (href is { Length: > 1 } && href[0] == '#')
                    {
                        var link = new Hyperlink();
                        CopyInlines(link.Inlines, element);
                        link.Click += (_, _) => { if (anchors.TryGetValue(Uri.UnescapeDataString(href[1..]), out var target)) target.BringIntoView(); };
                        return link;
                    }
                    var label = new Span { TextDecorations = TextDecorations.Underline, ToolTip = href };
                    label.SetResourceReference(TextElement.ForegroundProperty, SystemColors.HotTrackBrushKey);
                    CopyInlines(label.Inlines, element);
                    return label;
                default:
                    Span span = element.Name.LocalName switch
                    {
                        "strong" => new Bold(), "em" => new Italic(),
                        "del" or "s" => new Span { TextDecorations = TextDecorations.Strikethrough }, _ => new Span()
                    };
                    CopyInlines(span.Inlines, element);
                    return span;
            }
        }
    }

    private static void SetBorder(Block block, Thickness thickness)
    {
        block.BorderThickness = thickness;
        block.SetResourceReference(Block.BorderBrushProperty, SystemColors.InactiveBorderBrushKey);
    }

    private static void SetCodeBackground(TextElement element) =>
        element.SetResourceReference(TextElement.BackgroundProperty, "ControlFillColorSecondaryBrush");
}
