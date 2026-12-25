using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Builder.Core;
using Builder.Windows;
using Builder.Windows.Extensions;

internal static class ViewportEditing
{
    internal static void Check(string root)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckViewport(root); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void CheckViewport(string root)
    {
        const string original = "a\t👩‍💻e\u0301\r\nsecond\nthird";
        var path = Path.Combine(root, "viewport-editing.txt");
        File.WriteAllText(path, original);
        var document = TextDocument.Open(path);
        CheckHomeNavigation(document);
        CheckDoubleClickSelection(document);
        var viewport = new TextViewport();
        viewport.ShowDocument(document);
        Layout();
        var peer = UIElementAutomationPeer.CreatePeerForElement(viewport)!;
        var value = (IValueProvider)peer.GetPattern(PatternInterface.Value);
        Require(value.IsReadOnly && value.Value == document.Text && viewport.Focusable,
            "A read-only document must still accept keyboard focus for source selection and copying.");
        var hits = Enumerable.Range(25, 155).Select(x => viewport.CaretAt(new Point(x, 8))).Distinct().ToArray();
        Require(hits.SequenceEqual(new int?[] { 0, 1, 2, 7, 9 }),
            $"The rendered tab and joined clusters must hit only source boundaries, got {string.Join(',', hits)}.");

        viewport.PlaceCaret(2);
        var before = Render();
        Press(Key.Right, ModifierKeys.Shift);
        Require(viewport.CaretOffset == 7, "Selection must advance across a complete joined emoji.");
        var selected = Render();
        var rowBytes = 200 * 22 * 4;
        Require(!selected.AsSpan(25 * 4, rowBytes - 25 * 4).SequenceEqual(before.AsSpan(25 * 4, rowBytes - 25 * 4)) &&
            selected.AsSpan(rowBytes).SequenceEqual(before.AsSpan(rowBytes)),
            "A read-only selection must paint on its source row without affecting unrelated rows.");
        Press(Key.Right);
        Press(Key.Right);
        Require(viewport.CaretOffset == 9, "A combining mark must stay attached during navigation.");
        Press(Key.Right);
        Require(viewport.CaretOffset == 11, "A CRLF must be traversed as one unit.");

        var allowChange = true;
        viewport.ReplaceText = (start, length, text) =>
        {
            if (!allowChange) return false;
            document = document.WithText(document.Text.Remove(start, length).Insert(start, text));
            viewport.ShowEditedDocument(document, start, length, text.Length);
            return true;
        };
        Require(!value.IsReadOnly, "The established accessible Value pattern must reflect writeability.");
        Press(Key.Back);
        Require(value.Value == original.Remove(9, 2) && viewport.CaretOffset == 9, "Backspace must remove a complete CRLF.");
        allowChange = false;
        Press(Key.Z, ModifierKeys.Control);
        Require(value.Value == original.Remove(9, 2) && viewport.CaretOffset == 9, "Rejected undo must not change text or caret.");
        allowChange = true;
        Press(Key.Z, ModifierKeys.Control);
        Require(value.Value == original && viewport.CaretOffset == 11, "Undo must restore the source and caret.");
        Press(Key.Y, ModifierKeys.Control);
        Require(value.Value == original.Remove(9, 2), "Redo must reapply only the undone edit.");
        Press(Key.Z, ModifierKeys.Control);
        Press(Key.Enter);
        Require(value.Value == original.Insert(11, "\r\n"), "Enter must use the first original line ending.");
        viewport.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, viewport, "λ")) { RoutedEvent = TextCompositionManager.TextInputEvent });
        Require(value.Value == original.Insert(11, "\r\nλ"), "A routed text composition must insert at the caret.");
        Press(Key.Home, ModifierKeys.Control);
        Press(Key.Tab);
        Require(value.Value.StartsWith("\ta\t", StringComparison.Ordinal), "Tab must insert one raw tab.");
        value.SetValue(original);
        Require(value.Value == original, "Accessible replacement must use the same writable source path.");

        viewport.ShowDocument(document);
        Press(Key.Z, ModifierKeys.Control);
        Require(value.Value == original && viewport.CaretOffset == 0, "Opening a document must discard the old caret and edit history.");
        viewport.ShowInlays([new(0, false, "<Import />", new("Inlay", "Synthetic row", new Uri("https://example.com/")))]);
        Layout();
        Require(viewport.CaretAt(new Point(50, 28)) is null && viewport.CaretAt(new Point(42, 50)) == 11,
            "The inlay row must not supply a caret; the next visual row must map to the next source line.");
        Require(viewport.DocumentationAt(new Point(58, 28)) is not null, "Synthetic row documentation must still work.");
        Press(Key.Down);
        Require(viewport.CaretOffset == 11, "Vertical movement must skip an inlay row.");
        Press(Key.Delete);
        Layout();
        Require(viewport.CaretAt(new Point(42, 28)) == 11 && viewport.DocumentationAt(new Point(58, 28)) is null,
            "An accepted edit must clear stale inlay paint and hit geometry.");

        document = document.WithText(new string('x', 32_768) + string.Concat(Enumerable.Repeat("\na", 20)));
        viewport.ShowDocument(document);
        Layout();
        Press(Key.End);
        Require(viewport.CaretOffset == 32_768 && viewport.HorizontalOffset > 100_000 &&
            viewport.CaretAt(new Point(190, 9)) == 32_768, "Reveal and hit-test must reach the tail of the longest supported line.");
        Press(Key.End, ModifierKeys.Control);
        Require(viewport.CaretOffset == document.Text.Length && viewport.VerticalOffset > 0 && viewport.HorizontalOffset == 0,
            "Document End must scroll the caret into view on both axes.");

        var scroll = viewport.VerticalOffset;
        Press(Key.Tab);
        Require(viewport.VerticalOffset == scroll, "An edit whose caret remains visible must not reset scrolling.");
        Press(Key.A, ModifierKeys.Control);
        Press(Key.Delete);
        Require(value.Value.Length == 0, "Select All must include the whole source, not only visible fragments.");
        Press(Key.Enter);
        Require(value.Value == "\r\n", "A document without any line ending must use CRLF on Enter.");
        Press(Key.Z, ModifierKeys.Control);
        Press(Key.Z, ModifierKeys.Control);
        Require(value.Value.EndsWith("\na\t", StringComparison.Ordinal) && viewport.CaretOffset == value.Value.Length,
            "Undo must restore the selected source and its active end.");

        foreach (var (source, position, inserted) in new (string, Index, string)[]
        {
            ("heading\n \t  alpha beta", 17, "\n \t  "),
            ("  alpha", 1, "\r\n "),
            ("  alpha", 0, "\r\n"),
            (" \theading\r\n\t  ", ^0, "\r\n \t"),
            (" \talpha\nplain", 13, "\n"),
            (" \talpha\r\n\r\n\r\n", ^0, "\r\n \t"),
            (" \talpha\nplain\n\n\n", ^0, "\n"),
            (" \talpha\n  \n\n\n", ^0, "\n \t"),
            ("\n\t\n\n", ^0, "\n"),
        })
        {
            var offset = position.GetOffset(source.Length);
            document = document.WithText(source);
            viewport.ShowDocument(document);
            viewport.PlaceCaret(offset);
            Press(Key.Enter);
            Require(value.Value == source.Insert(offset, inserted) && viewport.CaretOffset == offset + inserted.Length,
                $"Enter at offset {offset} must preserve indentation, skipping empty and whitespace-only lines when needed.");
            Press(Key.Z, ModifierKeys.Control);
            Require(value.Value == source && viewport.CaretOffset == offset, "One undo must remove the newline and its indentation.");
            Press(Key.Y, ModifierKeys.Control);
            Require(value.Value == source.Insert(offset, inserted) && viewport.CaretOffset == offset + inserted.Length,
                "One redo must restore the newline and its indentation.");
        }

        document = document.WithText(" \talpha\n    beta");
        viewport.ShowDocument(document);
        viewport.PlaceCaret(6);
        Press(Key.End, ModifierKeys.Control | ModifierKeys.Shift);
        Press(Key.Enter);
        Require(value.Value == " \talph\n \t" && viewport.CaretOffset == value.Value.Length,
            "Enter over a multi-line selection must inherit indentation from the start of the replaced range.");

        var fullLine = new string(' ', 32_768);
        document = document.WithText(" \talpha\n" + fullLine);
        viewport.ShowDocument(document);
        viewport.PlaceCaret(document.GetLineStart(1));
        Press(Key.Enter);
        Require(value.Value == " \talpha\n\n" + fullLine && viewport.CaretOffset == document.GetLineStart(2),
            "Enter must still split a full-length line when no inherited indentation can fit.");

        const string nearLimitStart = "  x\n";
        var nearLimit = nearLimitStart + string.Concat(Enumerable.Repeat(new string('x', 8191) + '\n', 1024))[4..^2];
        document = document.WithText(nearLimit);
        viewport.ShowDocument(document);
        viewport.PlaceCaret(3);
        Press(Key.Enter);
        Require(value.Value == nearLimit.Insert(3, "\n ") && viewport.CaretOffset == 5,
            "Enter must still insert a newline and any indentation that fits within the encoded file limit.");
        Press(Key.Z, ModifierKeys.Control);
        Press(Key.Left, ModifierKeys.Shift);
        Press(Key.Enter);
        Require(value.Value == nearLimit.Remove(2, 1).Insert(2, "\n  "),
            "Space freed by replacing a selection must count toward the indentation budget.");

        var utf16Path = Path.Combine(root, "viewport-indent-limit-utf16.txt");
        var utf16NearLimit = nearLimit[..(nearLimit.Length / 2 - 1)];
        File.WriteAllText(utf16Path, utf16NearLimit, System.Text.Encoding.Unicode);
        document = TextDocument.Open(utf16Path);
        viewport.ShowDocument(document);
        viewport.PlaceCaret(3);
        Press(Key.Enter);
        Require(value.Value == utf16NearLimit.Insert(3, "\n") && viewport.CaretOffset == 4,
            "The indentation budget must include the original encoding and BOM.");

        document = document.WithText("class\r\nmid\t👩‍💻\nreturn");
        viewport.ShowDocument(document);
        var lastLine = document.GetLineStart(2);
        viewport.ShowHighlights([new(0, 5, 0), new(7, 3, 1), new(lastLine, 6, 2)]);
        viewport.PlaceCaret(8); // Inside the middle span, before an expanded tab and supplementary characters.
        var highlighted = Render(); // Keep the caret-word layer off the two rows compared below.
        Press(Key.Delete);
        var edited = Render();
        Require(edited.AsSpan(0, rowBytes).SequenceEqual(highlighted.AsSpan(0, rowBytes)) &&
            edited.AsSpan(2 * rowBytes).SequenceEqual(highlighted.AsSpan(2 * rowBytes)),
            "Unchanged rows above and below an edit must keep their exact highlighted pixels without a parser response.");
        viewport.ShowHighlights([]);
        var plain = Render();
        Require(!plain.AsSpan(0, rowBytes).SequenceEqual(edited.AsSpan(0, rowBytes)) &&
            !plain.AsSpan(2 * rowBytes).SequenceEqual(edited.AsSpan(2 * rowBytes)) &&
            plain.AsSpan(rowBytes, rowBytes).SequenceEqual(edited.AsSpan(rowBytes, rowBytes)),
            "Only the intersecting span should be dropped; disabling highlighting must still clear everything.");
        Console.WriteLine("PASS Windows viewport selection pixels, Unicode navigation, inlay hit mapping, auto-indent and editing history");

        void Press(Key key, ModifierKeys modifiers = ModifierKeys.None) =>
            Require(viewport.HandleEditingKey(key, modifiers), $"{key} was not handled.");

        byte[] Render()
        {
            Layout();
            var image = new RenderTargetBitmap(200, 75, 96, 96, PixelFormats.Pbgra32);
            image.Render(viewport);
            var pixels = new byte[200 * 75 * 4];
            image.CopyPixels(pixels, 200 * 4, 0);
            return pixels;
        }

        void Layout()
        {
            viewport.Measure(new Size(200, 75));
            viewport.Arrange(new Rect(0, 0, 200, 75));
            viewport.UpdateLayout();
        }
    }

    private static void CheckDoubleClickSelection(TextDocument document)
    {
        const string source = "first\r\n\tcafe\u0301_42.tail\r\n";
        document = document.WithText(source);
        var viewport = new TextViewport();
        viewport.ShowDocument(document);
        viewport.Measure(new Size(250, 100));
        viewport.Arrange(new Rect(0, 0, 250, 100));
        viewport.UpdateLayout();

        var start = document.GetLineStart(1) + 1;
        var separator = source.IndexOf('.');
        var y = 28d;
        var word = HitCaret(start + 2);
        var lastHalf = HitCaret(separator);
        Require(viewport.SelectAtPointer(word, 1, ModifierKeys.None), "Single click must reach the laid-out source.");
        ExpectSelection(start + 2, start + 2, "Single click must place the caret without selecting the word.");
        viewport.CompletePointerSelection(word);
        Require(viewport.SelectAtPointer(word, 2, ModifierKeys.None), "Double-click must reach the laid-out source.");
        ExpectSelection(start, separator, "Double-click must select the whole identifier, including its accent, underscore and digits.");
        DoubleClick(lastHalf);
        ExpectSelection(start, separator, "A click on the right half of the final glyph must select the clicked word, not its neighbor.");
        var nextWord = HitCaret(separator + 3);
        DoubleClick(nextWord);
        ExpectSelection(separator + 1, source.LastIndexOf('\r'), "Punctuation must separate adjacent words.");
        DoubleClick(new Point(230, y));
        var end = source.LastIndexOf('\r');
        ExpectSelection(end, end, "Double-clicking past the text must not select the last word.");

        viewport.SelectAtPointer(word, 1, ModifierKeys.None);
        viewport.CompletePointerSelection(nextWord);
        viewport.SelectAtPointer(word, 2, ModifierKeys.None);
        ExpectSelection(start + 2, start + 2, "A second press after a drag must place the caret, even when WPF reports ClickCount 2.");
        viewport.CompletePointerSelection(nextWord);
        ExpectSelection(start + 2, separator + 3, "Another drag must still work immediately after the first one.");

        var justBeforeWord = new Point(word.X - 1, y);
        var beforeOffset = viewport.CaretAt(justBeforeWord);
        Require(beforeOffset is not null && beforeOffset != start + 2,
            "The one-pixel drag fixture must straddle a caret boundary.");
        viewport.SelectAtPointer(justBeforeWord, 1, ModifierKeys.None);
        viewport.CompletePointerSelection(word);
        viewport.SelectAtPointer(justBeforeWord, 2, ModifierKeys.None);
        ExpectSelection(beforeOffset!.Value, beforeOffset.Value, "A short drag that selected text is not a click.");

        viewport.SelectAtPointer(word, 1, ModifierKeys.None);
        viewport.CompletePointerSelection(word);
        viewport.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        viewport.SelectAtPointer(word, 2, ModifierKeys.None);
        ExpectSelection(start + 2, start + 2, "A press after leaving the viewport must not use the earlier viewport click.");
        Console.WriteLine("PASS Windows viewport double-click word selection");

        void DoubleClick(Point point)
        {
            viewport.SelectAtPointer(point, 1, ModifierKeys.None);
            viewport.CompletePointerSelection(point);
            viewport.SelectAtPointer(point, 2, ModifierKeys.None);
        }

        Point HitCaret(int offset) => Enumerable.Range(0, 250).Select(x => new Point(x, y))
            .First(point => viewport.CaretAt(point) == offset);

        void ExpectSelection(int anchor, int caret, string message) =>
            Require(viewport.CaptureNavigationPosition() is { } position && position.Anchor == anchor &&
                position.Caret == caret, message);
    }

    private static void CheckHomeNavigation(TextDocument document)
    {
        var viewport = new TextViewport();
        document = document.WithText("plain\r\n \t\u2003indented\r\n \t\r\n");
        viewport.ShowDocument(document);
        var lineStart = document.GetLineStart(1);
        var firstContent = lineStart + 3;
        viewport.PlaceCaret(firstContent + 4);
        ExpectHome(firstContent, "Home from within the text must skip leading whitespace.");
        ExpectHome(lineStart, "Home at the first non-whitespace character must move to column 0.");
        ExpectHome(firstContent, "Home at column 0 must return to the first non-whitespace character.");
        viewport.PlaceCaret(lineStart + 1);
        ExpectHome(firstContent, "Home from within the indentation must move to the first non-whitespace character.");
        ExpectHome(0, "Ctrl+Home must still move to the start of the document.", ModifierKeys.Control);

        viewport.PlaceCaret(3);
        ExpectHome(0, "Home on an unindented line must move to column 0.");
        ExpectHome(0, "Repeated Home on an unindented line must stay at column 0.");
        var whitespaceLine = document.GetLineStart(2);
        viewport.PlaceCaret(whitespaceLine + 2);
        ExpectHome(whitespaceLine, "Home on a whitespace-only line must move to column 0.");
        ExpectHome(whitespaceLine, "Repeated Home on a whitespace-only line must stay at column 0.");
        viewport.PlaceCaret(document.Text.Length);
        ExpectHome(document.Text.Length, "Home on an empty final line must stay on that line.");

        viewport.ShowDocument(document.WithText("  \u0301x"));
        viewport.PlaceCaret(4);
        ExpectHome(1, "Home must land before the grapheme containing the first non-whitespace character.");
        ExpectHome(0, "Home must toggle from the normalized grapheme boundary to column 0.");
        ExpectHome(1, "Home must toggle back to the normalized grapheme boundary.");
        Console.WriteLine("PASS Windows viewport Home navigation");

        void ExpectHome(int expected, string message, ModifierKeys modifiers = ModifierKeys.None)
        {
            Require(viewport.HandleEditingKey(Key.Home, modifiers), "Home must be handled by the viewport.");
            Require(viewport.CaretOffset == expected, message);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
