using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Builder.Windows.Extensions.Standalone;

namespace Builder.Windows.Extensions;

internal static partial class WebScriptHover
{
    private static readonly Dictionary<string, ElementDocumentation> UtilityTypes = new(StringComparer.Ordinal)
    {
        ["Partial"] = Utility("Partial", "Partial<T>", "Make every property of T optional.", "partialtype"),
        ["Required"] = Utility("Required", "Required<T>", "Make every property of T required.", "requiredtype"),
        ["Readonly"] = Utility("Readonly", "Readonly<T>", "Prevent assignment to the properties of T.", "readonlytype"),
        ["Record"] = Utility("Record", "Record<Keys, Type>", "Construct an object type whose keys are Keys and whose values have type Type.", "recordkeys-type"),
        ["Pick"] = Utility("Pick", "Pick<T, Keys>", "Keep only the selected properties of T.", "picktype-keys"),
        ["Omit"] = Utility("Omit", "Omit<T, Keys>", "Keep the properties of T other than the selected keys.", "omittype-keys"),
        ["Exclude"] = Utility("Exclude", "Exclude<Union, Excluded>", "Remove union members assignable to Excluded.", "excludeuniontype-excludedmembers"),
        ["Extract"] = Utility("Extract", "Extract<T, Union>", "Keep union members of T assignable to Union.", "extracttype-union"),
        ["NonNullable"] = Utility("NonNullable", "NonNullable<T>", "Exclude null and undefined from T.", "nonnullabletype"),
        ["Parameters"] = Utility("Parameters", "Parameters<T>", "Extract a tuple of the parameter types of function type T.", "parameterstype"),
        ["ReturnType"] = Utility("ReturnType", "ReturnType<T>", "Extract the return type of function type T.", "returntypetype"),
        ["Awaited"] = Utility("Awaited", "Awaited<T>", "Unwrap the result type of awaiting T, including nested promises.", "awaitedtype"),
    };

    private static readonly Dictionary<string, ElementDocumentation> BuiltIns = new(StringComparer.Ordinal)
    {
        ["JSON.parse"] = Standard("JSON.parse", "JSON.parse(text, reviver?)", "Parse JSON text into a JavaScript value. An optional reviver can transform values during parsing.", "sec-json.parse"),
        ["JSON.stringify"] = Standard("JSON.stringify", "JSON.stringify(value, replacer?, space?)", "Serialize a JavaScript value as JSON with optional filtering and indentation.", "sec-json.stringify"),
        ["Array.isArray"] = Standard("Array.isArray", "Array.isArray(value)", "Test whether the value is an array.", "sec-array.isarray"),
        ["Array.from"] = Standard("Array.from", "Array.from(items, mapFn?, thisArg?)", "Build an array from an iterable or array-like value, optionally mapping its items.", "sec-array.from"),
        ["Object.keys"] = Standard("Object.keys", "Object.keys(value)", "Return the object's own enumerable string keys.", "sec-object.keys"),
        ["Object.values"] = Standard("Object.values", "Object.values(value)", "Return values of the object's own enumerable string-keyed properties.", "sec-object.values"),
        ["Object.entries"] = Standard("Object.entries", "Object.entries(value)", "Return key–value pairs for the object's own enumerable string-keyed properties.", "sec-object.entries"),
        ["Object.assign"] = Standard("Object.assign", "Object.assign(target, ...sources)", "Copy enumerable own properties from sources onto target and return target.", "sec-object.assign"),
        ["Promise.all"] = Standard("Promise.all", "Promise.all(iterable)", "Fulfill with results in input order when all inputs fulfill, or reject when any input rejects.", "sec-promise.all"),
        ["Promise.resolve"] = Standard("Promise.resolve", "Promise.resolve(value)", "Return a promise that adopts the result of value if it is thenable, or fulfills with value otherwise.", "sec-promise.resolve"),
        ["Number.isNaN"] = Standard("Number.isNaN", "Number.isNaN(value)", "Test for the numeric NaN value without coercing the argument.", "sec-number.isnan"),
        ["Number.isFinite"] = Standard("Number.isFinite", "Number.isFinite(value)", "Test whether value is a finite number without coercing it.", "sec-number.isfinite"),
        ["Array.prototype.map"] = Standard("Array.prototype.map", "array.map(callback, thisArg?)", "Build a new array by applying callback to each present element.", "sec-array.prototype.map"),
        ["Array.prototype.filter"] = Standard("Array.prototype.filter", "array.filter(callback, thisArg?)", "Build a new array containing the elements that pass the callback's test.", "sec-array.prototype.filter"),
        ["Array.prototype.find"] = Standard("Array.prototype.find", "array.find(predicate, thisArg?)", "Return the first element matching the predicate, or undefined.", "sec-array.prototype.find"),
        ["Array.prototype.reduce"] = Standard("Array.prototype.reduce", "array.reduce(callback, initialValue?)", "Combine the elements into a single result using an accumulator.", "sec-array.prototype.reduce"),
    };

    internal static IEnumerable<DocumentationSpan> Find(SyntaxTree tree)
    {
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var declarations = new Dictionary<string, (SyntaxToken Name, SyntaxToken Function)>(StringComparer.Ordinal);
        foreach (var token in tree.Tokens)
        {
            if (token.Type == "function_declaration" &&
                (token.Parent?.Type == "program" || token.Parent is { Type: "export_statement", Parent.Type: "program" }) &&
                token.Children().FirstOrDefault(child => child.Type == "identifier") is { } name)
            {
                var spelling = Identifier(tree, name);
                if (!declarations.TryAdd(spelling, (name, token))) ambiguous.Add(spelling);
            }
            else if (token.Type is "shorthand_property_identifier_pattern" or "nested_identifier" && token.End > token.Start)
                ambiguous.Add(Identifier(tree, token));
        }

        // A bare use that isn't a direct call, member receiver or type reference may bind the name.
        // Suppress ambiguous results rather than assuming that a spelling proves symbol identity.
        foreach (var token in tree.Tokens)
        {
            if (token.Type is not ("identifier" or "type_identifier") || token.End == token.Start) continue;
            var spelling = Identifier(tree, token);
            if (declarations.TryGetValue(spelling, out var declaration) && declaration.Name == token) continue;
            if (token.Parent?.Type == "arguments" || IsFirstChildOf(token, "call_expression") ||
                IsFirstChildOf(token, "member_expression") || IsTypeReference(token)) continue;
            ambiguous.Add(spelling);
        }

        var localDocs = new Dictionary<string, ElementDocumentation>(StringComparer.Ordinal);
        foreach (var (spelling, (name, function)) in declarations)
        {
            var body = function.Children().FirstOrDefault(child => child.Type == "statement_block");
            if (body is null || body.Start - function.Start is <= 0 or > 240 || spelling.Length > 120) continue;
            var wrappedFunction = function.Parent is { Type: "export_statement" } export ? export : function;
            var summary = CommentBefore(tree, wrappedFunction);
            var signature = tree.Source[function.Start..body.Start].Trim();
            var doc = new ElementDocumentation(spelling, summary, null, Signature: signature);
            localDocs.Add(spelling, doc);
            yield return name.Hover(doc);
        }

        foreach (var token in tree.Tokens)
        {
            if (token.Type == "member_expression" && token.Children().ToArray() is [var receiver, { Type: "." }, { Type: "property_identifier" } member])
            {
                var declaringType = receiver.Type switch
                {
                    "identifier" => Identifier(tree, receiver),
                    "array" => "Array.prototype",
                    _ => null,
                };
                if (declaringType is not null && !ambiguous.Contains(declaringType) &&
                    (receiver.Type != "identifier" || !declarations.ContainsKey(declaringType)) &&
                    BuiltIns.TryGetValue(declaringType + "." + Identifier(tree, member), out var doc))
                    yield return member.Hover(doc);
            }
            else if (token.Type is "identifier" or "type_identifier" && token.End > token.Start)
            {
                var spelling = Identifier(tree, token);
                if (ambiguous.Contains(spelling)) continue;
                if (IsTypeReference(token) && UtilityTypes.TryGetValue(spelling, out var utility)) yield return token.Hover(utility);
                else if (IsFirstChildOf(token, "call_expression") && localDocs.TryGetValue(spelling, out var function))
                    yield return token.Hover(function);
            }
        }
    }

    private static bool IsFirstChildOf(SyntaxToken token, string type) =>
        token.Parent?.Type == type && token.Parent.Children().FirstOrDefault() == token;

    private static bool IsTypeReference(SyntaxToken token) => token.Type == "type_identifier" && IsFirstChildOf(token, "generic_type");

    private static string Identifier(SyntaxTree tree, SyntaxToken token)
    {
        var spelling = tree.Text(token);
        if (!spelling.Contains('\\')) return spelling;
        return IdentifierEscape().Replace(spelling, static match =>
        {
            var hex = match.ValueSpan[2..];
            if (hex[0] == '{') hex = hex[1..^1].TrimStart('0');
            if (hex.IsEmpty) return "\0";
            return int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) &&
                Rune.TryCreate(value, out var rune) ? rune.ToString() : match.Value;
        });
    }

    [GeneratedRegex(@"\\u(?:\{[0-9A-Fa-f]+\}|[0-9A-Fa-f]{4})")]
    private static partial Regex IdentifierEscape();

    private static string CommentBefore(SyntaxTree tree, SyntaxToken declaration)
    {
        if (declaration.Previous is not { Type: "comment" } comment || comment.End - comment.Start < 5 ||
            !tree.Source.AsSpan(comment.Start, 3).SequenceEqual("/**") ||
            !tree.Source.AsSpan(comment.End - 2, 2).SequenceEqual("*/") ||
            !tree.Source.AsSpan(comment.End, declaration.Start - comment.End).Trim().IsEmpty) return "";
        var length = Math.Min(1200, comment.End - comment.Start - 5);
        return string.Join('\n', tree.Source.Substring(comment.Start + 3, length).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimStart('*').Trim()).Where(line => line.Length > 0));
    }

    private static ElementDocumentation Standard(string name, string signature, string summary, string anchor) =>
        new(name, summary, new($"https://tc39.es/ecma262/#{anchor}"), LinkLabel: "ECMAScript specification", Signature: signature);

    private static ElementDocumentation Utility(string name, string signature, string summary, string anchor) =>
        new(name, summary, new($"https://www.typescriptlang.org/docs/handbook/utility-types.html#{anchor}"),
            LinkLabel: "TypeScript handbook", Signature: signature);
}
