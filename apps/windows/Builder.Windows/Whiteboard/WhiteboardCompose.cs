using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Builder.Windows;

// Extract only service names and direct depends_on declarations. Never resolve aliases, includes, overrides, or variables.
internal static class WhiteboardCompose
{
    internal sealed record Service(string Name, int Line, int Column, string[] Dependencies);

    internal static Service[] Read(string source, CancellationToken token)
    {
        using var text = new System.IO.StringReader(source);
        var parser = new Parser(text);
        var services = new Dictionary<string, Service>(StringComparer.Ordinal);
        var events = 0;
        var depth = 0;
        Next();
        if (parser.Current is not StreamStart) throw new FormatException();
        Next();
        if (parser.Current is StreamEnd) return [];
        if (parser.Current is not DocumentStart) throw new FormatException();
        Next();
        Map(key =>
        {
            if (key.Value != "services") { Skip(); return; }
            Map(service =>
            {
                if (service.Value == "<<") { Skip(); return; }
                if (!Name(service.Value) || services.ContainsKey(service.Value) || services.Count >= 120) throw new FormatException();
                if (parser.Current is not MappingStart) { Skip(); return; }
                var dependencies = new HashSet<string>(StringComparer.Ordinal);
                Map(field =>
                {
                    if (field.Value != "depends_on") { Skip(); return; }
                    if (parser.Current is MappingStart)
                        Map(dependency => { if (Name(dependency.Value)) dependencies.Add(dependency.Value); Skip(); });
                    else if (parser.Current is SequenceStart)
                    {
                        Next();
                        while (parser.Current is not SequenceEnd)
                        {
                            if (parser.Current is Scalar item && Name(item.Value)) dependencies.Add(item.Value);
                            Skip();
                        }
                        Next();
                    }
                    else Skip();
                });
                services.Add(service.Value, new(service.Value, checked((int)service.Start.Line), checked((int)service.Start.Column), [.. dependencies]));
            });
        });
        if (parser.Current is not DocumentEnd) throw new FormatException();
        Next();
        if (parser.Current is not StreamEnd) throw new FormatException();
        return services.Values.ToArray();

        void Next()
        {
            token.ThrowIfCancellationRequested();
            if (++events >= 40_000 || !parser.MoveNext()) throw new FormatException();
            if (parser.Current is MappingStart or SequenceStart && ++depth > 64) throw new FormatException();
            if (parser.Current is MappingEnd or SequenceEnd) depth--;
        }

        void Skip()
        {
            if (parser.Current is Scalar or AnchorAlias) { Next(); return; }
            if (parser.Current is not (MappingStart or SequenceStart)) throw new FormatException();
            var start = depth;
            do Next(); while (depth >= start);
            Next();
        }

        void Map(Action<Scalar> readValue)
        {
            if (parser.Current is not MappingStart) { Skip(); return; }
            Next();
            while (parser.Current is not MappingEnd)
            {
                var key = parser.Current as Scalar;
                Skip();
                if (key is not null) readValue(key);
                else Skip();
            }
            Next();
        }

        static bool Name(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }
}
