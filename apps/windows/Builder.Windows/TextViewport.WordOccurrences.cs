using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Builder.Core;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    private static readonly DependencyPropertyKey WordOverviewPropertyKey = DependencyProperty.RegisterReadOnly(nameof(WordOverview),
        typeof(WordOccurrenceOverview), typeof(TextViewport), new PropertyMetadata(WordOccurrenceOverview.Empty));
    public static readonly DependencyProperty WordOverviewProperty = WordOverviewPropertyKey.DependencyProperty;
    public WordOccurrenceOverview WordOverview => (WordOccurrenceOverview)GetValue(WordOverviewProperty);

    private readonly DrawingGroup wordOccurrenceLayer = new();
    private Selection? caretWord;
    private string? occurrenceWord;
    private int[] wordOffsets = [];
    private CancellationTokenSource? occurrenceRequest;

    private void ClearWordOccurrences()
    {
        var pending = occurrenceRequest;
        occurrenceRequest = null;
        pending?.Cancel();
        occurrenceWord = null;
        caretWord = null;
        wordOffsets = [];
        SetValue(WordOverviewPropertyKey, WordOccurrenceOverview.Empty);
    }

    private void UpdateWordOccurrences()
    {
        if (document is not { HasLongLines: false } snapshot || selection.Start != selection.End)
        {
            ClearWordOccurrences();
            return;
        }
        if (caretWord is { } current && current.Start <= CaretOffset && CaretOffset < current.End) return;
        if (WordAt(CaretOffset) is not { } word)
        {
            ClearWordOccurrences();
            return;
        }
        var source = snapshot.Text.AsSpan(word.Start, word.End - word.Start);
        if (source.SequenceEqual(occurrenceWord))
        {
            caretWord = word;
            return;
        }
        var text = source.ToString();
        ClearWordOccurrences();
        caretWord = word;
        occurrenceWord = text;
        var request = occurrenceRequest = new();
        _ = ScanWordOccurrencesAsync(snapshot, text, request);
    }

    private async Task ScanWordOccurrencesAsync(TextDocument snapshot, string word, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            // Coalesce caret movement and typing, then scan the immutable buffer off the UI thread.
            await Task.Delay(45, token).ConfigureAwait(false);
            var result = await Task.Run(() => FindWordOccurrences(snapshot, word, token), token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(occurrenceRequest, request) || !ReferenceEquals(document, snapshot)) return;
                occurrenceRequest = null;
                wordOffsets = result.Offsets;
                SetValue(WordOverviewPropertyKey, result.Overview);
                RefreshEditingLayers();
            }, DispatcherPriority.Background, token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            // Serialize disposal with the UI's cancellation of superseded requests.
            try { await Dispatcher.InvokeAsync(request.Dispose, DispatcherPriority.Background); }
            catch (OperationCanceledException) { request.Dispose(); } // The dispatcher is shutting down.
        }
    }

    private static (int[] Offsets, WordOccurrenceOverview Overview) FindWordOccurrences(TextDocument snapshot, string word,
        CancellationToken token)
    {
        List<int> offsets = [], lines = [];
        for (var line = 0; line < snapshot.LineCount; line++)
        {
            token.ThrowIfCancellationRequested();
            var source = snapshot.GetLine(line);
            if (source.IndexOf(word, StringComparison.Ordinal) < 0) continue;
            var lineStart = snapshot.GetLineStart(line);
            // Walk each candidate line once; overlapping substrings of long identifiers are not words.
            var elements = System.Text.Ascii.IsValid(source) ? null : StringInfo.ParseCombiningCharacters(source.ToString());
            var foundOnLine = false;
            var length = elements?.Length ?? source.Length;
            for (var index = 0; index < length;)
            {
                var start = elements?[index] ?? index;
                index++;
                if (!IsWordCharacter(snapshot.Text, lineStart + start)) continue;
                while (index < length && IsWordCharacter(snapshot.Text, lineStart + (elements?[index] ?? index))) index++;
                var end = index < length ? elements?[index] ?? index : source.Length;
                if (!source[start..end].SequenceEqual(word)) continue;
                offsets.Add(lineStart + start);
                foundOnLine = true;
            }
            if (foundOnLine) lines.Add(line);
        }
        return (offsets.ToArray(), new(snapshot.LineCount, lines.ToArray()));
    }

    private void DrawWordOccurrences(DrawingContext drawing)
    {
        if (document is not { } snapshot || caretWord is not { } word) return;
        var brush = SystemParameters.HighContrast ? SystemColors.HighlightBrush : WordOccurrenceRail.Accent;
        var y = firstRow * RowHeight - VerticalOffset + 2;
        foreach (var row in rows)
        {
            if (row.SourceLine >= 0)
            {
                var start = snapshot.GetLineStart(row.SourceLine);
                var end = start + snapshot.GetLine(row.SourceLine).Length;
                var left = gutter - SourceOrigin;
                var right = ActualWidth - SourceOrigin;
                if (right <= 0 || left >= row.Width) { y += RowHeight; continue; }
                var (from, to) = WordCandidateBounds(row, snapshot.GetLine(row.SourceLine), start, end, left, right,
                    word.End - word.Start);
                var index = Array.BinarySearch(wordOffsets, from);
                if (index < 0) index = ~index;
                while (index < wordOffsets.Length && wordOffsets[index] < to)
                {
                    var match = wordOffsets[index++];
                    if (match != word.Start) DrawWord(match, 0.16);
                }
                if (word.Start >= start && word.Start < end) DrawWord(word.Start, 0.09);

                void DrawWord(int offset, double opacity)
                {
                    var displayStart = DisplayColumn(row, offset - start);
                    var displayEnd = DisplayColumn(row, offset - start + word.End - word.Start);
                    drawing.PushOpacity(SystemParameters.HighContrast ? opacity * 2 : opacity);
                    foreach (var geometry in SelectionGeometry(row, SourceOrigin, y, displayStart, displayEnd, gutter, ActualWidth))
                        drawing.DrawGeometry(brush, null, geometry);
                    drawing.Pop();
                }
            }
            y += RowHeight;
        }
    }

    private (int From, int To) WordCandidateBounds(PaintRow row, ReadOnlySpan<char> source, int start, int end,
        double left, double right, int wordLength)
    {
        if (left <= 0 && right >= row.Width) return (start, end);
        if (System.Text.Ascii.IsValid(source))
        {
            var from = left > 0 ? Math.Max(start, CaretInRow(row, left, out _) - wordLength) : start;
            var to = right < row.Width ? Math.Min(end, CaretInRow(row, right, out _) + 1) : end;
            return (from, to);
        }

        // Each fragment occupies a contiguous physical band, but a bidi run inside it can reverse source order.
        // Keep every logical offset in intersecting fragments and let shaped geometry clip individual words.
        var x = 0d;
        var column = 0;
        var first = -1;
        foreach (var fragment in row.Fragments)
        {
            if (x >= right) break;
            x += fragment.WidthIncludingTrailingWhitespace;
            if (first < 0 && x > left) first = column;
            column += fragment.Text.Length;
        }
        return first < 0 ? (end, end) :
            (Math.Max(start, start + SourceColumn(row, first) - wordLength + 1), start + SourceColumn(row, column));
    }
}
