using System.Diagnostics;
using Builder.Extensions.Api;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Builder.Extensions.Compose;

public sealed class ComposeExtension : ISourceAnalysisExtension, IDocumentExtension
{
    public string Id => "Compose";
    public string Name => "Docker Compose";
    public string Summary => "Compose YAML diagnostics and field help without running Docker.";
    public string? NoResultNotice => "Docker Compose analysis exceeded its budget.";
    public IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host) => new BackgroundAnalyzer(this);

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#203949"),
        new(IconShape.RoundedRectangle(10, 12, 15, 10, 2) + " " + IconShape.RoundedRectangle(28, 12, 10, 10, 2),
            Fill: "#387697", Stroke: "#A9DEF9", StrokeWidth: 2.2),
        new(IconShape.RoundedRectangle(7, 25, 34, 11, 2.5), Fill: "#254E65", Stroke: "#A9DEF9", StrokeWidth: 2.2),
        new("M16 15v4m17-4v4M13 29v3m7-3v3m7-3v3m7-3v3", Stroke: "#D6EFFB", StrokeWidth: 1.8),
    ]);

    public int MaxSourceLength => 512 * 1024;
    private const int MaxEvents = 40_000;
    private const int MaxDepth = 64;
    private const string Reference = "https://docs.docker.com/reference/compose-file/";

    private enum Scope { Other, Home, Services, Service }

    private sealed class Container(bool mapping, Scope scope)
    {
        internal Scope Scope { get; } = scope;
        internal HashSet<string>? Keys { get; } = mapping ? new(StringComparer.Ordinal) : null;
        internal bool ExpectsKey { get; set; } = mapping;
        internal string? PendingKey { get; set; }
    }

    public bool Supports(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant() is
        "compose" or "docker-compose" or "compose.override" or "docker-compose.override" &&
        Path.GetExtension(path).ToLowerInvariant() is ".yaml" or ".yml";

    public SourceAnalysis? Analyze(IExtensionDocument document, CancellationToken cancellation)
    {
        var source = document.Text;
        if (source.Length > MaxSourceLength) return null;
        cancellation.ThrowIfCancellationRequested();
        var budget = Stopwatch.StartNew();
        using var reader = new StringReader(source);
        var scanner = new Scanner(reader, skipComments: false);
        var parser = new Parser(scanner);
        var stack = new Stack<Container>();
        var highlights = new List<SourceHighlight>();
        var diagnostics = new List<SourceDiagnostic>();
        var hovers = new List<SourceHover>();
        var documents = 0;
        try
        {
            for (var count = 0; ; count++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (count == MaxEvents || budget.ElapsedMilliseconds >= 500) return null;
                if (!parser.MoveNext()) break;
                switch (parser.Current)
                {
                    case Comment comment:
                        Highlight(comment, SourceHighlightKind.Comment);
                        continue;
                    case DocumentStart start:
                        if (++documents == 2) Diagnose(start, "Use one YAML document per Compose file.", true);
                        continue;
                    case MappingEnd or SequenceEnd:
                        stack.Pop();
                        continue;
                    case not (MappingStart or SequenceStart or Scalar or AnchorAlias):
                        continue;
                }

                var node = parser.Current!;
                stack.TryPeek(out var parent);
                var isKey = parent is { ExpectsKey: true };
                var scalar = node as Scalar;
                var scope = Scope.Other;
                if (isKey)
                {
                    parent!.ExpectsKey = false;
                    parent.PendingKey = scalar?.Value;
                    if (scalar is { } key)
                    {
                        if (!parent.Keys!.Add(key.Value)) Diagnose(key, "Duplicate YAML key in this mapping.", true);
                        var help = parent.Scope switch
                        {
                            Scope.Home => RootFields.GetValueOrDefault(key.Value),
                            Scope.Service => ServiceFields.GetValueOrDefault(key.Value),
                            _ => null
                        };
                        if (help is not null && Range(key) is var (offset, length) && length > 0)
                            hovers.Add(new(offset, length, help));
                        if (parent.Scope == Scope.Home && key.Value == "version")
                            Diagnose(key, "The top-level version field is obsolete; Compose ignores it.", false);
                    }
                }
                else if (parent?.Keys is not null)
                {
                    parent.ExpectsKey = true;
                    if (parent.Scope == Scope.Home && parent.PendingKey == "services")
                    {
                        scope = Scope.Services;
                        ExpectMapping(node, "The services field should be a mapping of service names.");
                    }
                    else if (parent.Scope == Scope.Services && parent.PendingKey is not (null or "<<"))
                    {
                        scope = Scope.Service;
                        ExpectMapping(node, "A service should be a mapping of settings such as image and ports.");
                    }
                    parent.PendingKey = null;
                }
                else if (parent is null)
                {
                    scope = Scope.Home;
                    ExpectMapping(node, "The Compose document should be a mapping, typically starting with services.");
                }

                if (node is MappingStart or SequenceStart)
                {
                    if (stack.Count >= MaxDepth) return null;
                    stack.Push(new(node is MappingStart, scope));
                }
                else Highlight(node, isKey ? SourceHighlightKind.Key : node is AnchorAlias ? SourceHighlightKind.Alias :
                    scalar!.Style == ScalarStyle.Plain ? SourceHighlightKind.PlainValue : SourceHighlightKind.QuotedValue);
            }
        }
        catch (YamlException error)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = (int)Math.Clamp(error.Start.Index, 0, source.Length);
            // Use an insertion point at EOF or just before a newline so the squiggle remains visible.
            var length = start < source.Length && source[start] is not ('\r' or '\n') ? 1 : 0;
            if (length != 0 && char.IsSurrogatePair(source, start)) length++;
            diagnostics.Add(new(start, length, $"YAML syntax: {error.Message}", true));
        }
        catch (ArgumentOutOfRangeException error) when (error.ParamName is "utf32" or "highSurrogate" or "lowSurrogate")
        {
            // YamlDotNet's quoted scalar scanner can let Char conversion errors escape
            // instead of raising YamlException. Its cursor is just past the offending escape.
            cancellation.ThrowIfCancellationRequested();
            var position = (int)Math.Clamp(scanner.CurrentPosition.Index, 0, source.Length);
            var searchStart = Math.Max(0, position - 10);
            var escape = source.AsSpan(searchStart, position - searchStart).LastIndexOf('\\');
            var start = escape >= 0 ? searchStart + escape : position;
            diagnostics.Add(new(start, position - start, "YAML syntax: Invalid Unicode escape in a quoted scalar.", true));
        }

        highlights.Sort((left, right) => left.Start.CompareTo(right.Start));
        var end = 0;
        var spans = new List<SourceHighlight>(highlights.Count);
        foreach (var highlight in highlights)
        {
            if (highlight.Start < end) continue;
            spans.Add(highlight);
            end = highlight.Start + highlight.Length;
        }
        return new([.. spans], [.. diagnostics.OrderBy(item => item.Start)], [.. hovers]);

        (int Start, int Length) Range(ParsingEvent item)
        {
            var start = (int)Math.Clamp(item.Start.Index, 0, source.Length);
            return (start, (int)Math.Clamp(item.End.Index - start, 0, source.Length - start));
        }

        void Highlight(ParsingEvent item, SourceHighlightKind kind)
        {
            var (start, length) = Range(item);
            if (length != 0) highlights.Add(new(start, length, kind));
        }

        void Diagnose(ParsingEvent item, string message, bool error)
        {
            var (start, length) = Range(item);
            diagnostics.Add(new(start, length, message, error));
        }

        void ExpectMapping(ParsingEvent item, string message)
        {
            // Empty values are common while editing, and aliases/tags may be resolved by Compose later.
            if (item is NodeEvent node && node.Tag.IsEmpty &&
                (item is SequenceStart || item is Scalar value && value.Value.Length != 0 &&
                    (value.Style != ScalarStyle.Plain || value.Value is not ("null" or "Null" or "NULL" or "~"))))
                Diagnose(item, message, true);
        }
    }

    private static SourceDocumentation Field(string name, string description, string page) =>
        new(name, description, new Uri(Reference + page), LinkLabel: "Docker documentation");
    private static SourceDocumentation ContainerField(string name, string description) => Field(name, description, "container-spec/#" + name);
    private static SourceDocumentation WorkloadField(string name, string description) => Field(name, description, "workload-spec/#" + name);

    private static readonly Dictionary<string, SourceDocumentation> RootFields = new(StringComparer.Ordinal)
    {
        ["services"] = Field("services", "Lists the named services in this application and their container settings.", "services/"),
        ["name"] = Field("name", "Sets a default project name for this Compose application.", "version-and-name/#name-top-level-element"),
        ["version"] = Field("version", "Obsolete. It does not select a Compose schema version.", "version-and-name/#version-top-level-element-obsolete"),
        ["networks"] = Field("networks", "Declares networks that services can join.", "networks/"),
        ["volumes"] = Field("volumes", "Declares named storage that services can mount.", "volumes/"),
        ["configs"] = Field("configs", "Declares configuration sources that services can use.", "configs/"),
        ["secrets"] = Field("secrets", "Declares secret sources. Grant each service access separately.", "secrets/"),
        ["include"] = Field("include", "Includes other Compose application models. Builder does not load these files.", "include/")
    };

    private static readonly Dictionary<string, SourceDocumentation> ServiceFields = new(StringComparer.Ordinal)
    {
        ["image"] = ContainerField("image", "Selects the container image, optionally with a tag or digest, such as nginx:alpine."),
        ["build"] = Field("build", "Builds an image from a context path or a structured build configuration.", "build/"),
        ["command"] = ContainerField("command", "Overrides the image’s default command as a string or argument list."),
        ["entrypoint"] = ContainerField("entrypoint", "Overrides the image’s default entrypoint."),
        ["ports"] = WorkloadField("ports", "Publishes a container port to the host. Quote short mappings such as \"8080:80\"."),
        ["expose"] = WorkloadField("expose", "Declares container ports without publishing them on the host."),
        ["environment"] = ContainerField("environment", "Sets container environment variables as a mapping or a list of NAME=value entries."),
        ["env_file"] = ContainerField("env_file", "Loads container environment variables from one or more files."),
        ["volumes"] = ContainerField("volumes", "Mounts storage inside the container, for example app-data:/var/lib/app."),
        ["networks"] = ContainerField("networks", "Connects the service to named networks."),
        ["network_mode"] = ContainerField("network_mode", "Selects a network mode instead of attaching the service to Compose networks."),
        ["healthcheck"] = WorkloadField("healthcheck", "Sets the command and timing used to check container health."),
        ["depends_on"] = WorkloadField("depends_on", "Declares service dependencies. Use condition: service_healthy to wait for a dependency’s health check."),
        ["restart"] = Field("restart", "Sets the policy for restarting a stopped container.", "services/#restart"),
        ["profiles"] = WorkloadField("profiles", "Makes the service opt-in when a matching profile is active."),
        ["configs"] = ContainerField("configs", "Grants the service access to declared configuration files."),
        ["secrets"] = ContainerField("secrets", "Grants the service access to declared secrets."),
        ["extends"] = WorkloadField("extends", "Reuses another service definition, optionally from another Compose file.")
    };
}
