using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Builder.Extensions.Api;

namespace Builder.Extensions.Oak;

/// <summary>
/// Highlights Oak and shows what the Oak compiler says about the buffer. The rules of the language live only
/// in the compiler: this runs <c>oak check</c>, which parses and checks the text without running it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class OakExtension(Func<string?>? findCompiler = null)
    : IDocumentExtension, IAsyncSourceAnalysisExtension
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);
    private readonly Func<string?> findCompiler = findCompiler ?? (() => FindCompiler(installed: null));

    public string Id => "Oak";
    public string Name => "Oak";
    public string Summary => "Syntax highlighting, and errors and runtime checks from your Oak compiler.";
    public int MaxSourceLength => 512 * 1024;
    public IExtensionTool Tool => release;
    private static readonly OakCompiler release = new();

    public IAsyncSourceAnalysisExtension CreateAnalyzer(IExtensionHost host)
    {
        var settings = host.SettingsDirectory;
        return new OakExtension(() => FindCompiler(release.Discover(settings)));
    }

    public ExtensionIcon Icon { get; } = new(
    [
        new(IconShape.RoundedRectangle(0, 0, 48, 48, 11), Fill: "#2C3A24"),
        new("M12 22 C12 13 18 10 24 10 C30 10 36 13 36 22 Z", Fill: "#8A6A3D"),
        new("M15 22 H33 C33 31 29 37 24 40 C19 37 15 31 15 22 Z", Fill: "#C9A15B"),
        new("M24 10 V6", Stroke: "#E4CB98", StrokeWidth: 3),
    ]);

    public bool Supports(string filePath) =>
        Path.GetExtension(filePath).Equals(".oak", StringComparison.OrdinalIgnoreCase);

    public async Task<SourceAnalysis?> AnalyzeAsync(IExtensionDocument document, CancellationToken cancellation)
    {
        var source = document.Text;
        if (source.Length > MaxSourceLength) return null;
        var (diagnostics, hovers) = await CheckAsync(source, cancellation).ConfigureAwait(false);
        return new(Highlight(source), diagnostics, hovers);
    }

    [GeneratedRegex(@"(?<comment>//[^\r\n]*)|(?<number>\b[0-9]+\b)|(?<word>\b[A-Za-z_][A-Za-z0-9_]*\b)")]
    private static partial Regex Tokens();

    private static List<SourceHighlight> Highlight(string source)
    {
        var highlights = new List<SourceHighlight>();
        var declaring = false;
        foreach (Match token in Tokens().Matches(source))
        {
            SourceHighlightKind? kind = token.Value switch
            {
                _ when token.Groups["comment"].Success => SourceHighlightKind.Comment,
                _ when token.Groups["number"].Success => SourceHighlightKind.PlainValue,
                "function" or "return" or "if" or "unproven" or "while" or "mutable" => SourceHighlightKind.Keyword,
                "Int32" or "Int64" or "CurrentProcess" => SourceHighlightKind.Type,
                _ when declaring => SourceHighlightKind.Key,
                _ => null,
            };
            if (!token.Groups["comment"].Success) declaring = token.Value == "function";
            if (kind is { } found) highlights.Add(new(token.Index, token.Length, found));
        }
        return highlights;
    }

    // OAK_PATH names the compiler; otherwise it is the one Builder installed, or one on PATH. Relative entries
    // are skipped so that opening a folder never runs a program found inside it.
    private static string? FindCompiler(string? installed)
    {
        if (Environment.GetEnvironmentVariable("OAK_PATH") is { Length: > 0 } named)
            return Path.IsPathFullyQualified(named) && File.Exists(named) ? named : null;
        return installed ?? (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, "oak.exe"))
            .FirstOrDefault(File.Exists);
    }

    private async Task<(IReadOnlyList<SourceDiagnostic>, IReadOnlyList<SourceHover>)> CheckAsync(string source, CancellationToken cancellation)
    {
        static (SourceDiagnostic[], SourceHover[]) Unavailable(string reason) => ([new(0, 0, reason)], []);
        if (findCompiler() is not { } compiler)
            return Unavailable("Oak compiler not found. Set up Oak from View → Extensions to see errors.");
        var start = new ProcessStartInfo(compiler, ["check", "--hover"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(compiler),
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(CheckTimeout);
        Process? process = null;
        try
        {
            process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardInput.WriteAsync(source.AsMemory(), limit.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            var report = await output.ConfigureAwait(false);
            return process.ExitCode == 0
                ? Parse(source, report)
                : Unavailable("This Oak compiler could not check the file. It may be too old for `oak check --hover`.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return Unavailable("The Oak compiler took too long to check this file.");
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            return Unavailable("The Oak compiler could not be run.");
        }
        finally
        {
            if (process is { HasExited: false }) process.Kill();
            process?.Dispose();
        }
    }

    // Lines are tab-separated. A diagnostic is severity, line, column and message. A hover is "hover", line,
    // column, title and detail. Lines and columns start at 1.
    private static (List<SourceDiagnostic>, List<SourceHover>) Parse(string source, string report)
    {
        var lineStarts = new List<int> { 0 };
        for (var index = 0; index < source.Length; index++)
            if (source[index] == '\n') lineStarts.Add(index + 1);
        var diagnostics = new List<SourceDiagnostic>();
        var hovers = new List<SourceHover>();
        foreach (var entry in report.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.TrimEnd('\r').Split('\t') is not [var kind, var line, var column, var message, .. var rest] ||
                !int.TryParse(line, out var row) || !int.TryParse(column, out var offset) ||
                row < 1 || row > lineStarts.Count || offset < 1) continue;
            var start = Math.Min(lineStarts[row - 1] + offset - 1, source.Length);
            // The compiler reports a position; mark the word there, or else one character.
            var end = start;
            while (end < source.Length && (char.IsAsciiLetterOrDigit(source[end]) || source[end] == '_')) end++;
            if (end == start && end < source.Length && source[end] is not ('\r' or '\n')) end++;
            // The host shows one annotation of a kind for each range, so join those that share one.
            var same = diagnostics.FindIndex(found => found.Start == start);
            if (kind != "hover")
            {
                if (same >= 0)
                    diagnostics[same] = diagnostics[same] with { Message = diagnostics[same].Message + "\n" + message };
                else diagnostics.Add(new(start, end - start, message, kind == "error"));
            }
            else if (rest is [var detail])
            {
                // Where there is already a diagnostic, add to it instead of showing a second popup over it.
                if (same >= 0)
                    diagnostics[same] = diagnostics[same] with { Message = $"{diagnostics[same].Message}\n{message}. {detail}" };
                // A relative link is no link.
                else hovers.Add(new(start, end - start,
                    new(message, detail, new Uri("", UriKind.Relative), "")));
            }
        }
        return (diagnostics, hovers);
    }
}
