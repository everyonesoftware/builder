using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Builder.Core;
using Builder.Windows.Extensions;

namespace Builder.Windows;

public sealed partial class TextViewport
{
    private const int MaxUndoActions = 256;
    private const int MaxUndoCharacters = 512 * 1024;
    private readonly LinkedList<Edit> undo = new();
    private readonly Stack<Edit> redo = new();
    private int historyCharacters;
    private readonly record struct Selection(int Anchor, int Caret)
    {
        public int Start => Math.Min(Anchor, Caret);
        public int End => Math.Max(Anchor, Caret);
    }
    private sealed record Edit(int Start, string Removed, string Inserted, Selection Before, Selection After)
    {
        public int Cost => Removed.Length + Inserted.Length;
    }

    private Selection selection;
    private double? preferredColumn;
    private int graphemeLine = -1;
    private int[] graphemes = [];
    private bool revealAfterMeasure;
    private bool revealMatchAfterMeasure;
    private DispatcherTimer? selectionDragTimer;
    private Point? plainClickStart;
    private bool completedPlainClick;

    internal Func<int, int, string, bool>? ReplaceText { get; set; }
    internal Action<string> WriteClipboardText { get; set; } = text => Clipboard.SetText(text, TextDataFormat.UnicodeText);
    internal Func<IndentationContext, string?>? SuggestIndentation { get; set; }
    internal int CaretOffset => selection.Caret;
    internal void PlaceCaret(int offset) => MoveCaret(offset, extend: false);

    internal readonly record struct NavigationPosition(int Anchor, int Caret, double Horizontal, double Vertical);

    internal NavigationPosition? CaptureNavigationPosition() => document is null ? null :
        new(selection.Anchor, selection.Caret, HorizontalOffset, VerticalOffset);

    internal void RestoreNavigationPosition(NavigationPosition position)
    {
        ClearHovers();
        preferredColumn = null;
        revealAfterMeasure = false;
        SetSelection(new(NormalizeCaret(position.Anchor), NormalizeCaret(position.Caret)), reveal: false);
        SetVerticalOffset(position.Vertical);
        SetHorizontalOffset(position.Horizontal);
    }

    internal void SelectSearchMatch(int start, int length)
    {
        preferredColumn = null;
        SetSelection(new(NormalizeCaret(start), NormalizeCaret(start + length, forward: true)), reveal: false);
        RevealCaret(revealMatch: true);
    }

    private void ResetEditing()
    {
        EndSelectionDrag();
        plainClickStart = null;
        completedPlainClick = false;
        undo.Clear();
        redo.Clear();
        historyCharacters = 0;
        selection = default;
        preferredColumn = null;
        revealAfterMeasure = false;
    }

    private int[] Graphemes(int line)
    {
        if (graphemeLine != line)
        {
            graphemes = StringInfo.ParseCombiningCharacters(document!.GetLine(line).ToString());
            graphemeLine = line;
        }
        return graphemes;
    }

    private int NormalizeCaret(int offset, bool forward = false)
    {
        if (document is null) return 0;
        offset = Math.Clamp(offset, 0, document.Text.Length);
        var (line, column) = document.GetPosition(offset);
        var start = document.GetLineStart(line);
        var end = start + document.GetLine(line).Length;
        if (offset > end) return forward ? document.GetLineStart(line + 1) : end; // Inside CRLF.
        if (offset == end || column == 0) return offset;
        if (document.GetLongLineBlocks(line) is { } blocks)
            return start + LongGraphemeBoundary(line, blocks, column, forward, strict: false);
        var elements = Graphemes(line);
        var index = Array.BinarySearch(elements, column);
        if (index >= 0) return offset;
        index = ~index;
        return forward ? (index == elements.Length ? end : start + elements[index]) : start + elements[index - 1];
    }

    private int Neighbor(int offset, bool forward)
    {
        var (line, column) = document!.GetPosition(offset);
        var start = document.GetLineStart(line);
        var length = document.GetLine(line).Length;
        if (forward && column == length) return line + 1 == document.LineCount ? offset : document.GetLineStart(line + 1);
        if (!forward && column == 0) return line == 0 ? 0 : document.GetLineStart(line - 1) + document.GetLine(line - 1).Length;
        if (document.GetLongLineBlocks(line) is { } blocks)
            return start + LongGraphemeBoundary(line, blocks, column, forward, strict: true);
        var elements = Graphemes(line);
        var index = Array.BinarySearch(elements, column);
        if (forward) return start + (index + 1 < elements.Length ? elements[index + 1] : length);
        return start + (index < 0 ? elements[^1] : elements[index - 1]);
    }

    private void MoveCaret(int offset, bool extend, bool keepColumn = false, bool reveal = true)
    {
        offset = NormalizeCaret(offset);
        if (!keepColumn) preferredColumn = null;
        SetSelection(new(extend ? selection.Anchor : offset, offset), reveal);
    }

    private void SetSelection(Selection value, bool reveal = true)
    {
        selection = value;
        UpdateWordOccurrences();
        if (reveal) RevealCaret();
        RefreshEditingLayers();
    }

    private bool ApplyEdit(int start, int length, string text)
    {
        if (document is null || ReplaceText is not { } replace) return false;
        if (document.Text.AsSpan(start, length).SequenceEqual(text))
        {
            MoveCaret(start + text.Length, extend: false);
            return true;
        }
        var before = selection;
        // Don't allocate a whole-buffer removal just to discard an oversized undo entry.
        var removed = length + text.Length <= MaxUndoCharacters ? document.Text.Substring(start, length) : null;
        if (!replace(start, length, text)) return false;
        preferredColumn = null;
        var offset = NormalizeCaret(start + text.Length, forward: true);
        SetSelection(new(offset, offset));
        if (removed is null)
        {
            undo.Clear();
            redo.Clear();
            historyCharacters = 0;
            return true;
        }
        while (redo.TryPop(out var abandoned)) historyCharacters -= abandoned.Cost;
        var edit = new Edit(start, removed, text, before, selection);
        undo.AddLast(edit);
        historyCharacters += edit.Cost;
        while (undo.Count > MaxUndoActions || historyCharacters > MaxUndoCharacters)
        {
            historyCharacters -= undo.First!.Value.Cost;
            undo.RemoveFirst();
        }
        return true;
    }

    private bool ReplaceSelection(string value) => ApplyEdit(selection.Start, selection.End - selection.Start, value);

    private void UndoOrRedo(bool forward)
    {
        if (ReplaceText is not { } replace) return;
        var edit = forward ? (redo.TryPeek(out var next) ? next : null) : undo.Last?.Value;
        if (edit is null || !replace(edit.Start, forward ? edit.Removed.Length : edit.Inserted.Length,
                forward ? edit.Inserted : edit.Removed)) return;
        if (forward) { redo.Pop(); undo.AddLast(edit); }
        else { undo.RemoveLast(); redo.Push(edit); }
        preferredColumn = null;
        SetSelection(forward ? edit.After : edit.Before);
    }

    private string IndentedNewLine()
    {
        var source = document!;
        var newline = source.LineCount < 2 ? "\r\n" :
            source.Text[source.GetLine(0).Length..source.GetLineStart(1)];
        var indent = InheritedIndentation(source, selection.Start, out var referenceOffset);
        if (SuggestIndentation?.Invoke(new(source, selection.Start, selection.End, referenceOffset, indent.ToString())) is { } suggested &&
            suggested.AsSpan().IndexOfAnyExcept(' ', '\t') < 0)
            indent = suggested;
        if (indent.IsEmpty) return newline;
        var (endLine, endColumn) = source.GetPosition(selection.End);
        var trailingLength = source.GetLine(endLine).Length - endColumn;
        var indentLength = Math.Min(indent.Length, TextDocument.MaxLineLength - trailingLength);
        indentLength = source.GetFittingIndentLength(selection.Start, selection.End - selection.Start, newline, indentLength);
        return string.Concat(newline, indent[..indentLength]);
    }

    private static ReadOnlySpan<char> InheritedIndentation(TextDocument source, int start, out int referenceOffset)
    {
        // With a selection, the new line starts where the replacement begins, not at the active caret.
        var (line, column) = source.GetPosition(start);
        var text = source.GetLine(line);
        referenceOffset = start;
        if (text.IsWhiteSpace())
        {
            do
            {
                if (line == 0) { referenceOffset = 0; return []; }
                text = source.GetLine(--line);
            } while (text.IsWhiteSpace());
            column = text.Length;
            referenceOffset = source.GetLineStart(line) + column;
        }
        var prefix = text[..column];
        var length = 0;
        while (length < prefix.Length && prefix[length] is ' ' or '\t') length++;
        return prefix[..length];
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled) e.Handled = HandleEditingKey(e.Key, Keyboard.Modifiers);
    }

    internal bool HandleEditingKey(Key key, ModifierKeys modifiers)
    {
        if (document is null || (modifiers & ~(ModifierKeys.Shift | ModifierKeys.Control)) != 0) return false;
        var shift = modifiers.HasFlag(ModifierKeys.Shift);
        var control = modifiers.HasFlag(ModifierKeys.Control);
        var writable = ReplaceText is not null;
        if (control)
        {
            switch (key)
            {
                case Key.A when !shift:
                    preferredColumn = null;
                    SetSelection(new(0, document.Text.Length), reveal: false);
                    return true;
                case Key.C when !shift: CopySelection(); return true;
                case Key.X when !shift:
                    if (writable && CopySelection()) ReplaceSelection("");
                    return true;
                case Key.V when !shift:
                    if (writable) PasteClipboard();
                    return true;
                case Key.Z: UndoOrRedo(shift); return true;
                case Key.Y when !shift: UndoOrRedo(forward: true); return true;
                case not (Key.Home or Key.End): return false;
            }
        }
        var (line, _) = document.GetPosition(CaretOffset);
        switch (key)
        {
            case Key.Left:
            case Key.Right:
                var forward = key == Key.Right;
                MoveCaret(!shift && selection.Start != selection.End
                    ? (forward ? selection.End : selection.Start) : Neighbor(CaretOffset, forward), shift);
                return true;
            case Key.Up:
            case Key.Down:
                MoveCaretVertically(line, key == Key.Up ? -1 : 1, shift);
                return true;
            case Key.Home:
                if (control) MoveCaret(0, shift);
                else
                {
                    var text = document.GetLine(line);
                    var content = text.TrimStart();
                    var lineStart = document.GetLineStart(line);
                    var firstContent = content.IsEmpty ? lineStart : NormalizeCaret(lineStart + text.Length - content.Length);
                    MoveCaret(CaretOffset == firstContent ? lineStart : firstContent, shift);
                }
                return true;
            case Key.End:
                MoveCaret(control ? document.Text.Length : document.GetLineStart(line) + document.GetLine(line).Length, shift);
                return true;
            case Key.Back when writable:
            case Key.Delete when writable:
                if (selection.Start != selection.End) ReplaceSelection("");
                else
                {
                    var other = Neighbor(CaretOffset, key == Key.Delete);
                    if (other != CaretOffset) ApplyEdit(Math.Min(other, CaretOffset), Math.Abs(other - CaretOffset), "");
                }
                return true;
            case Key.Enter when writable: ReplaceSelection(IndentedNewLine()); return true;
            case Key.Tab when writable && !shift: ReplaceSelection("\t"); return true;
            default: return false;
        }
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || document is null || ReplaceText is null || e.Text.Length == 0 ||
            e.Text.Any(character => char.IsControl(character) && character != '\u0085')) return;
        // Text composition, including AltGr/IME input, supplies text rather than translated key codes.
        ReplaceSelection(e.Text);
        e.Handled = true;
    }

    private bool CopySelection()
    {
        if (document is null || selection.Start == selection.End) return false;
        try
        {
            WriteClipboardText(document.Text[selection.Start..selection.End]);
            return true;
        }
        catch (ExternalException) { return false; } // Another application can hold the clipboard open.
    }

    private void PasteClipboard()
    {
        try
        {
            if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                ReplaceSelection(Clipboard.GetText(TextDataFormat.UnicodeText));
        }
        catch (ExternalException) { }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        ClearHovers();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!e.Handled) e.Handled = SelectAtPointer(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers);
    }

    internal bool SelectAtPointer(Point point, int clickCount, ModifierKeys modifiers)
    {
        // WPF counts presses, including a press that became a drag.
        var doubleClick = clickCount == 2 && completedPlainClick && modifiers == ModifierKeys.None;
        completedPlainClick = false;
        plainClickStart = null;
        if (document is null || !IsEnabled || CaretAt(point, out var hit) is not { } offset) return false;
        ClearHovers();
        Focus();
        if (doubleClick && hit is { } character && WordAt(character) is { } word)
        {
            // A regular drag's mouse-up would shrink this selection back to the clicked caret.
            preferredColumn = null;
            SetSelection(word, reveal: false);
            return true;
        }
        MoveCaret(offset, modifiers.HasFlag(ModifierKeys.Shift), reveal: false);
        if (clickCount == 1 && modifiers == ModifierKeys.None) plainClickStart = point;
        CaptureMouse();
        return true;
    }

    private Selection? WordAt(int hit)
    {
        if (document is not { } source || !IsWordCharacter(source.Text, hit)) return null;
        var (line, column) = source.GetPosition(hit);
        if (source.GetLongLineBlocks(line) is not null) return null; // A single word can span the whole file.
        var lineStart = source.GetLineStart(line);
        var elements = Graphemes(line);
        var first = Array.BinarySearch(elements, column);
        if (first < 0) return null;
        var end = first + 1;
        while (first > 0 && IsWordCharacter(source.Text, lineStart + elements[first - 1])) first--;
        while (end < elements.Length && IsWordCharacter(source.Text, lineStart + elements[end])) end++;
        return new(lineStart + elements[first], lineStart +
            (end < elements.Length ? elements[end] : source.GetLine(line).Length));
    }

    private static bool IsWordCharacter(string text, int offset) => offset < text.Length && Rune.TryGetRuneAt(text, offset, out var rune) &&
        (Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.ConnectorPunctuation);

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured) return;
        CompletePointerSelection(e.GetPosition(this));
        e.Handled = true;
    }

    internal void CompletePointerSelection(Point point)
    {
        UpdateSelectionDrag(point);
        var completedClick = plainClickStart is not null;
        plainClickStart = null;
        EndSelectionDrag();
        completedPlainClick = completedClick;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        plainClickStart = null;
        selectionDragTimer?.Stop();
    }

    private void EndSelectionDrag()
    {
        selectionDragTimer?.Stop();
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void UpdateSelectionDrag(Point point)
    {
        if (plainClickStart is { } start && (Math.Abs(point.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(point.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance)) plainClickStart = null;
        if (ViewportHeight <= 0 || ViewportWidth <= gutter) return;
        if (point.Y < 0) LineUp();
        else if (point.Y >= ViewportHeight) LineDown();
        if (point.X < gutter) LineLeft();
        else if (point.X >= ViewportWidth) LineRight();
        var bounded = new Point(Math.Clamp(point.X, gutter, ViewportWidth - 0.01), Math.Clamp(point.Y, 0, ViewportHeight - 0.01));
        if (CaretAt(bounded) is { } offset)
        {
            if (offset != selection.Anchor) plainClickStart = null;
            MoveCaret(offset, extend: true, reveal: false);
        }
        if (bounded == point) { selectionDragTimer?.Stop(); return; }
        plainClickStart = null;
        if (selectionDragTimer is null)
        {
            selectionDragTimer = new() { Interval = TimeSpan.FromMilliseconds(45) };
            selectionDragTimer.Tick += (_, _) =>
            {
                if (IsMouseCaptured && Mouse.LeftButton == MouseButtonState.Pressed) UpdateSelectionDrag(Mouse.GetPosition(this));
                else EndSelectionDrag();
            };
        }
        selectionDragTimer.Start();
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusedChanged(e);
        RefreshEditingLayers();
    }
}
