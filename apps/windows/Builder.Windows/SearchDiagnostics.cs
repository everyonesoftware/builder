using System.Diagnostics;
using System.Globalization;
using Builder.Core;

namespace Builder.Windows;

// One bounded, in-memory snapshot per search tab. Never accept paths, queries, snippets, or exception messages here.
internal sealed class SearchDiagnostics(SearchMode mode, int queryLength)
{
    private readonly object gate = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private string phase = "debounce", state = "running", scope = "pending", cache = "pending";
    private long phaseStarted = Stopwatch.GetTimestamp();
    private long? ended, debounce, queue, catalog, scan, firstName, firstText;
    private long readTicks, maxReadTicks, uiTicks, maxUiTicks, characters;
    private int? files, discoverySkipped, skipped;
    private int openBuffers, reads, failedReads, names, lines, batches;
    private bool? truncated;

    internal void Begin(string searchScope, int buffers)
    {
        lock (gate)
        {
            scope = searchScope;
            openBuffers = buffers;
            debounce = Advance("worker queue");
        }
    }

    internal void CatalogStarted(string cacheState)
    {
        lock (gate) { cache = cacheState; queue = Advance("catalog"); }
    }

    internal void ScanStarted(SearchCatalog snapshot)
    {
        lock (gate)
        {
            files = snapshot.Files.Count;
            discoverySkipped = snapshot.Skipped;
            catalog = Advance("scan");
        }
    }

    internal void ReadFinished(long ticks, int? length)
    {
        lock (gate)
        {
            reads++;
            if (length is { } size) characters += size; else failedReads++;
            readTicks += ticks;
            maxReadTicks = Math.Max(maxReadTicks, ticks);
        }
    }

    internal void SliceShown(IReadOnlyList<SearchHit> hits, int start, int end, long queuedAt)
    {
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (end == hits.Count)
            {
                var delay = now - queuedAt;
                uiTicks += delay;
                maxUiTicks = Math.Max(maxUiTicks, delay);
                batches++;
            }
            for (var i = start; i < end; i++)
                if (hits[i].Line is null) { names++; firstName ??= now - started; }
                else { lines++; firstText ??= now - started; }
        }
    }

    internal void Finish(string outcome, SearchSummary? summary = null)
    {
        lock (gate)
        {
            if (ended is not null) return;
            if (phase == "scan") scan = Elapsed(phaseStarted);
            if (phase == "catalog") catalog = Elapsed(phaseStarted);
            if (phase == "worker queue") queue = Elapsed(phaseStarted);
            if (phase == "debounce") debounce = Elapsed(phaseStarted);
            state = outcome;
            ended = Stopwatch.GetTimestamp();
            skipped = summary?.Skipped;
            truncated = summary?.Truncated;
        }
    }

    internal string Export()
    {
        lock (gate)
        {
            var current = ended is null ? Elapsed(phaseStarted) : (long?)null;
            return string.Join(Environment.NewLine,
                $"Builder Search diagnostics v1 | Builder {typeof(SearchDiagnostics).Assembly.GetName().Version?.ToString(3)}",
                $"state={state}; stage={phase}; elapsed_ms={Ms((ended ?? Stopwatch.GetTimestamp()) - started)}; current_stage_ms={Ms(current)}",
                FormattableString.Invariant($"scope={scope}; mode={mode}; query_utf16_length={queryLength}; open_buffers={openBuffers}; catalog_cache={cache}"),
                $"debounce_ms={Ms(debounce)}; worker_queue_ms={Ms(queue)}; catalog_ms={Ms(catalog)}; scan_ms={Ms(scan)}",
                $"first_filename_ms={Ms(firstName)}; first_content_ms={Ms(firstText)}; ui_delivery_ms_sum={Ms(uiTicks)}; ui_delivery_ms_max={Ms(maxUiTicks)}",
                FormattableString.Invariant($"catalog_files={Count(files)}; discovery_skipped={Count(discoverySkipped)}; read_attempts={reads}; read_failures={failedReads}; decoded_utf16_units={characters}; read_decode_ms_sum={Ms(readTicks)}; read_decode_ms_max={Ms(maxReadTicks)}"),
                FormattableString.Invariant($"batches_shown={batches}; filename_hits={names}; content_line_hits={lines}; skipped_total={Count(skipped)}; truncated={(truncated?.ToString().ToLowerInvariant() ?? "n/a")}"),
                "Times for first results include debounce. Read/decode and UI delivery overlap the scan; do not add them to scan time.");
        }
    }

    internal static long Elapsed(long start) => Stopwatch.GetTimestamp() - start;
    private long Advance(string next)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = now - phaseStarted;
        phase = next;
        phaseStarted = now;
        return elapsed;
    }

    private static string Ms(long? ticks) => ticks is { } value
        ? (value * 1000.0 / Stopwatch.Frequency).ToString("0.0", CultureInfo.InvariantCulture) : "n/a";
    private static string Count(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "n/a";
}