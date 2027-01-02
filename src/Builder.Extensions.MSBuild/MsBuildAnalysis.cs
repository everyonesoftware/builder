using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using Builder.Extensions.Api;

namespace Builder.Extensions.MSBuild;

internal sealed record MsBuildAnalysis(SourceHighlight[] Highlights, DocumentationSpan[] Hovers)
{
    internal MsBuildInlay[] Inlays { get; private init; } = [];
    private const string LegacyNamespace = "http://schemas.microsoft.com/developer/msbuild/2003";
    private const int MaxTokens = 250_000;
    private const int MaxDepth = 256;
    private const SourceHighlightKind Element = SourceHighlightKind.Key,
        Value = SourceHighlightKind.QuotedValue, Expression = SourceHighlightKind.PlainValue,
        Attribute = SourceHighlightKind.Alias, Comment = SourceHighlightKind.Comment;

    internal static bool Supports(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension.EndsWith("proj", StringComparison.Ordinal) ||
            extension is ".props" or ".targets" or ".projitems" or ".tasks" or ".overridetasks" ||
            (extension == ".user" && Path.GetExtension(Path.GetFileNameWithoutExtension(path)).EndsWith("proj", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsProject(string path) => Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

    internal static MsBuildAnalysis Parse(string source, CancellationToken cancellation, MsBuildPropertyTrace? trace = null, string? path = null)
    {
        var highlights = new List<SourceHighlight>();
        var names = new List<(int Start, int Length, string Role, string Name, string? Attribute)>();
        var references = new List<(int Start, int Length, string Name)>();
        var ancestors = new Stack<(string? Role, string Name)>();
        var declaredTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawLine = 1;
        var lineStart = 0;
        var projectNamespace = "";
        var sawRoot = false;
        string? sdk = null;
        int opening = -1, closing = -1;
        var closingBeforeLine = true;
        using var reader = XmlReader.Create(new StringReader(source), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = source.Length,
        });
        var location = (IXmlLineInfo)reader;
        try
        {
            while (highlights.Count < MaxTokens && reader.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                if (reader.Depth >= MaxDepth) break;
                var start = Offset();
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                    {
                        if (!sawRoot)
                        {
                            if (reader.LocalName != "Project" || reader.NamespaceURI is not ("" or LegacyNamespace))
                                return new([], []);
                            projectNamespace = reader.NamespaceURI;
                            sawRoot = true;
                            sdk = reader.GetAttribute("Sdk");
                            if (sdk is not null)
                            {
                                opening = EndOfOpeningTag(start);
                                if (reader.IsEmptyElement) { closing = opening; closingBeforeLine = false; }
                            }
                        }
                        var parent = ancestors.TryPeek(out var enclosing) ? enclosing.Role : null;
                        var name = reader.LocalName;
                        var role = reader.NamespaceURI == projectNamespace ? RoleFor(reader.Depth, parent, name) : null;
                        if (role == "UsingTask" && reader.GetAttribute("TaskName") is { Length: > 0 } taskName &&
                            !taskName.Contains("$(", StringComparison.Ordinal))
                        {
                            declaredTasks.Add(taskName);
                            declaredTasks.Add(taskName[(taskName.LastIndexOf('.') + 1)..]);
                        }
                        AddName(start, reader.Name.Length, role, name);
                        if (!reader.IsEmptyElement) ancestors.Push((role, name));
                        while (highlights.Count < MaxTokens && reader.MoveToNextAttribute())
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var attributeStart = Offset();
                            var length = reader.Name.Length;
                            Add(attributeStart, attributeStart + length, Attribute);
                            if (role is not null && (reader.NamespaceURI.Length == 0 || (role == "Project" && reader.Name == "xmlns")))
                                names.Add((attributeStart, length, role, name, reader.Name));
                            var quote = source.AsSpan(attributeStart + length).IndexOfAny('\'', '"') + attributeStart + length;
                            var end = source.IndexOf(source[quote], quote + 1);
                            AddValue(quote, end + 1, Value, role is not null && reader.NamespaceURI.Length == 0);
                        }
                        reader.MoveToElement();
                        break;
                    }
                    case XmlNodeType.EndElement:
                        var (closedRole, closedName) = ancestors.Pop();
                        AddName(start, reader.Name.Length, closedRole, closedName);
                        if (closedRole == "Project" && sdk is not null)
                        {
                            closing = start - 2;
                            var prefix = source.AsSpan(lineStart, closing - lineStart);
                            // XmlReader omits the Unicode line separators that the viewer treats as new rows.
                            closingBeforeLine = prefix[(prefix.LastIndexOfAny('\u0085', '\u2028', '\u2029') + 1)..].Trim().IsEmpty;
                        }
                        break;
                    case XmlNodeType.Comment:
                        AddDelimited(start, "<!--", "-->", Comment);
                        break;
                    case XmlNodeType.CDATA:
                        AddDelimited(start, "<![CDATA[", "]]>", Value);
                        break;
                    case XmlNodeType.ProcessingInstruction:
                    case XmlNodeType.XmlDeclaration:
                        AddDelimited(start, "<?", "?>", Comment);
                        break;
                    case XmlNodeType.Text:
                        if (ancestors.TryPeek(out var context) && context.Role is "Property" or "ItemMetadata")
                        {
                            var end = source.IndexOf('<', start);
                            AddValue(start, end < 0 ? source.Length : end, Value, expressions: true);
                        }
                        break;
                }
            }
        }
        catch (XmlException)
        {
            // Keep highlighting the valid prefix of an incomplete project. Never resolve DTDs or imports.
        }
        if (!sawRoot) return new([], []);
        var hovers = new List<DocumentationSpan>();
        var descriptions = new Dictionary<(string Role, string Name, string? Attribute), ElementDocumentation?>();
        foreach (var (start, length, role, name, attribute) in names)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!descriptions.TryGetValue((role, name, attribute), out var documentation))
            {
                var localTask = role == "Task" && declaredTasks.Contains(name);
                documentation = attribute is null ? MsBuildDocumentation.Find(role, name, localTask) :
                    MsBuildDocumentation.FindAttribute(role, name, attribute, localTask);
                descriptions.Add((role, name, attribute), documentation);
            }
            if (documentation is not null) hovers.Add(new(start, length, documentation));
        }
        var properties = new Dictionary<string, ElementDocumentation>(StringComparer.Ordinal);
        foreach (var (start, length, name) in references)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!properties.TryGetValue(name, out var documentation))
                properties[name] = documentation = MsBuildDocumentation.DescribeReference(name, trace);
            hovers.Add(new(start, length, documentation));
        }
        return new(highlights.ToArray(), hovers.OrderBy(span => span.Start).ToArray())
        {
            Inlays = MsBuildInlay.ForSdk(sdk, path, opening, closing, closingBeforeLine),
        };

        int EndOfOpeningTag(int start)
        {
            var quote = '\0';
            for (var cursor = start; cursor < source.Length; cursor++)
            {
                if ((cursor & 0x3fff) == 0) cancellation.ThrowIfCancellationRequested();
                var c = source[cursor];
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c is '\'' or '"') quote = c;
                else if (c == '>') return cursor;
            }
            return -1;
        }

        int Offset()
        {
            // XML counts only CR, LF and CRLF as newlines; Builder also indexes Unicode line separators.
            while (rawLine < location.LineNumber)
            {
                lineStart += source.AsSpan(lineStart).IndexOfAny('\r', '\n') + 1;
                if (source[lineStart - 1] == '\r' && lineStart < source.Length && source[lineStart] == '\n') lineStart++;
                rawLine++;
            }
            return lineStart + location.LinePosition - 1;
        }

        void Add(int start, int end, SourceHighlightKind kind)
        {
            if (end > start && highlights.Count < MaxTokens) highlights.Add(new(start, end - start, kind));
        }

        void AddName(int start, int length, string? role, string name)
        {
            Add(start, start + length, Element);
            if (role is not null) names.Add((start, length, role, name, null));
        }

        void AddDelimited(int content, string opening, string closing, SourceHighlightKind kind)
        {
            var end = source.IndexOf(closing, content, StringComparison.Ordinal);
            if (end >= 0) Add(content - opening.Length, end + closing.Length, kind);
        }

        void AddValue(int start, int end, SourceHighlightKind literalStyle, bool expressions)
        {
            var literal = start;
            if (expressions)
            {
                for (var i = start; i < end && highlights.Count < MaxTokens;)
                {
                    var marker = i;
                    var prefix = ReadXmlCharacter(ref i, end);
                    if (prefix is not ('$' or '@' or '%') || i == end) continue;
                    var cursor = i;
                    if (ReadXmlCharacter(ref cursor, end) != '(') continue;
                    var nameStart = cursor;
                    var depth = 1;
                    char quote = '\0';
                    while (cursor < end && depth != 0)
                    {
                        var ch = ReadXmlCharacter(ref cursor, end);
                        if (quote != '\0')
                        {
                            if (ch == quote) quote = '\0';
                        }
                        else if (ch is '\'' or '"' or '`') quote = ch;
                        else if (ch == '(') depth++;
                        else if (ch == ')') depth--;
                    }
                    if (depth != 0) break;
                    Add(literal, marker, literalStyle);
                    Add(marker, cursor, Expression);
                    if (prefix == '$')
                    {
                        var name = new StringBuilder();
                        var closed = false;
                        while (nameStart < cursor && name.Length <= 256)
                        {
                            var character = ReadXmlCharacter(ref nameStart, cursor);
                            if (character == ')') { closed = true; break; }
                            if (char.IsLetterOrDigit(character) || character is '_' or '-') name.Append(character);
                            else break;
                        }
                        if (closed && nameStart == cursor && name.Length is > 0 and <= 256 &&
                            (char.IsLetter(name[0]) || name[0] == '_'))
                            references.Add((marker, cursor - marker, name.ToString()));
                    }
                    i = literal = cursor;
                }
            }
            Add(literal, end, literalStyle);
        }

        // XmlReader has validated the text and expanded its character references. Decode one
        // raw character at a time here to keep the expression boundaries in the original source.
        char ReadXmlCharacter(ref int cursor, int end)
        {
            var ch = source[cursor++];
            if (ch != '&') return ch;
            var semicolon = source.IndexOf(';', cursor, end - cursor);
            if (semicolon < 0) return ch;
            var entity = source.AsSpan(cursor, semicolon - cursor);
            cursor = semicolon + 1;
            if (entity.Length > 1 && entity[0] == '#')
            {
                var hex = entity[1] == 'x';
                if (int.TryParse(entity[(hex ? 2 : 1)..], hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                    CultureInfo.InvariantCulture, out var codePoint) && (uint)codePoint <= char.MaxValue)
                    return (char)codePoint;
                return '\uFFFD'; // Supplementary characters cannot affect the ASCII expression delimiters.
            }
            return entity switch { "quot" => '"', "apos" => '\'', "amp" => '&', "lt" => '<', "gt" => '>', _ => ch };
        }
    }

    internal static string? RoleFor(int depth, string? parent, string name) => (depth, parent, name) switch
    {
        (0, _, "Project") => "Project",
        (_, "Project", "Sdk" or "Import" or "ImportGroup" or "PropertyGroup" or "ItemGroup" or "ItemDefinitionGroup" or "Choose" or "Target" or "UsingTask" or "ProjectExtensions") => name,
        (_, "ImportGroup", "Import") => name,
        (_, "Choose", "When" or "Otherwise") => name,
        (_, "When" or "Otherwise", "Choose" or "PropertyGroup" or "ItemGroup") => name,
        (_, "PropertyGroup", _) => "Property",
        (_, "ItemGroup", _) => "Item",
        (_, "ItemDefinitionGroup", _) => "ItemDefinition",
        (_, "Item" or "ItemDefinition", _) => "ItemMetadata",
        (_, "Target", "PropertyGroup" or "ItemGroup" or "OnError") => name,
        (_, "Target", _) => "Task",
        (_, "Task", "Output") => name,
        (_, "UsingTask", "ParameterGroup") => name,
        (_, "UsingTask", "Task") => "TaskBody",
        (_, "ParameterGroup", _) => "Parameter",
        _ => null,
    };
}
