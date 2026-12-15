using System.Text;

namespace Builder.Core;

public sealed class TextDocument
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int MaxLineLength = 32_768;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);
    private static readonly Encoding Utf32Le = new UTF32Encoding(false, false, true);
    private static readonly Encoding Utf32Be = new UTF32Encoding(true, false, true);
    private readonly string text;
    private readonly List<int> starts = [0];

    private TextDocument(string text, CancellationToken cancellation)
    {
        this.text = text;
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 0x3fff) == 0) cancellation.ThrowIfCancellationRequested();
            var character = text[index];
            if (IsLineBreak(character))
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                starts.Add(index + 1);
            }
            else
            {
                if (char.IsControl(character) && character != '\t')
                    throw new InvalidDataException("This file contains non-text control characters.");
                if (index - starts[^1] >= MaxLineLength)
                    throw new InvalidDataException("This file has a line longer than 32,768 characters.");
            }
        }
    }

    public int LineCount => starts.Count;
    public string Text => text;
    public int GetLineStart(int line) => starts[line];

    public (int Line, int Column) GetPosition(int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, text.Length);
        var line = starts.BinarySearch(offset);
        if (line < 0) line = ~line - 1;
        return (line, Math.Min(offset - starts[line], GetLine(line).Length));
    }

    public ReadOnlySpan<char> GetLine(int line)
    {
        var start = starts[line];
        var end = line + 1 == starts.Count ? text.Length : starts[line + 1];
        while (end > start && IsLineBreak(text[end - 1])) end--;
        return text.AsSpan(start, end - start);
    }

    private static bool IsLineBreak(char character) => character is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029';

    public static TextDocument Open(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Read(stream, cancellation);
    }

    // Callers that validate a file handle can decode that same file without reopening its path.
    public static TextDocument Read(FileStream stream, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var length = stream.Length;
        if (length > MaxBytes) throw new InvalidDataException("This file exceeds the 8 MiB viewing limit.");
        var bytes = new byte[(int)length];
        for (var offset = 0; offset < bytes.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = Math.Min(64 * 1024, bytes.Length - offset);
            stream.ReadExactly(bytes.AsSpan(offset, count));
            offset += count;
        }
        if (stream.ReadByte() != -1) throw new IOException("The file grew while it was being opened. Try again.");
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var (encoding, bomLength) = DetectEncoding(bytes);
            return new(encoding.GetString(bytes.AsSpan(bomLength)), cancellation);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("This file is not valid Unicode text (UTF-8 or BOM-marked UTF-16/32).", error);
        }
    }

    private static (Encoding Encoding, int BomLength) DetectEncoding(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xff, 0xfe, 0, 0, ..] => (Utf32Le, 4),
        [0, 0, 0xfe, 0xff, ..] => (Utf32Be, 4),
        [0xff, 0xfe, ..] => (Utf16Le, 2),
        [0xfe, 0xff, ..] => (Utf16Be, 2),
        [0xef, 0xbb, 0xbf, ..] => (Utf8, 3),
        _ => (Utf8, 0),
    };
}