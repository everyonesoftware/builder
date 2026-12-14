using System.Text;
using Builder.Core;

var root = Directory.CreateTempSubdirectory("builder-core-").FullName;
try
{
    var tests = new (string Name, Action Run)[]
    {
        ("Lists direct children, folders first", () =>
        {
            var folder = Path.Combine(root, "Zoo");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "nested.txt"), "nested");
            File.WriteAllText(Path.Combine(root, "alpha.txt"), "alpha");
            File.WriteAllText(Path.Combine(root, "beta.txt"), "beta");
            var entries = FolderTree.ReadChildren(root);
            Check(entries.Select(e => e.Name).SequenceEqual(["Zoo", "alpha.txt", "beta.txt"]), "Direct children in folders-first order");
            Check(entries[0] == new FolderEntry(folder, "Zoo", true, true), "Expandable directory metadata");
            Check(FolderTree.ReadChildren(folder).Single().Name == "nested.txt", "Child appears upon reading its folder");
        }),
        ("Indexes UTF-8 and mixed line endings without changing text", () =>
        {
            var path = Path.Combine(root, "mixed.txt");
            File.WriteAllText(path, "héllo 🌱\r\n\tsecond\rthird\n");
            var document = TextDocument.Open(path);
            Check(document.LineCount == 4, "Four lines including a trailing blank line");
            Check(document.GetLine(0).SequenceEqual("héllo 🌱"), "UTF-8 text");
            Check(document.GetLine(1).SequenceEqual("\tsecond"), "Retains tab in the model");
            Check(document.GetLine(2).SequenceEqual("third") && document.GetLine(3).IsEmpty, "Mixed endings");
        }),
        ("Decodes a UTF-16 BOM", () =>
        {
            var path = Path.Combine(root, "unicode.txt");
            File.WriteAllText(path, "builder 世界", Encoding.BigEndianUnicode);
            var document = TextDocument.Open(path);
            Check(document.LineCount == 1 && document.GetLine(0).SequenceEqual("builder 世界"), "UTF-16 BE text");
        }),
        ("Indexes Unicode line separators as distinct lines", () =>
        {
            var path = Path.Combine(root, "separators.txt");
            const string text = "one\u2028two\u2029three\u0085four";
            File.WriteAllText(path, text);
            var document = TextDocument.Open(path);
            Check(document.LineCount == 4 && document.GetLine(1).SequenceEqual("two") &&
                  document.GetLine(3).SequenceEqual("four"), "Each separator starts a new line");
            Check(document.Text == text, "Preserves the original separators");
        }),
        ("Handles empty files and rejects binary, oversized, and very long lines", () =>
        {
            var path = Path.Combine(root, "limits.txt");
            File.WriteAllBytes(path, []);
            var document = TextDocument.Open(path);
            Check(document.LineCount == 1 && document.GetLine(0).IsEmpty, "Empty document has one blank line");
            File.WriteAllBytes(path, [65, 0, 66]);
            Reject(() => TextDocument.Open(path), "Reject binary controls");
            File.WriteAllBytes(path, [0xFF, 0xFF]);
            Reject(() => TextDocument.Open(path), "Reject invalid UTF-8");
            File.WriteAllText(path, new string('a', 32_769));
            Reject(() => TextDocument.Open(path), "Reject a line beyond the viewport limit");
            using (var stream = File.Create(path)) stream.SetLength(8 * 1024 * 1024 + 1);
            Reject(() => TextDocument.Open(path), "Reject oversized file");
        }),
    };
    var failures = 0;
    foreach (var test in tests)
    {
        try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
        catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {test.Name}: {error.Message}"); }
    }
    return failures == 0 ? 0 : 1;
}
finally { Directory.Delete(root, recursive: true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception(message);
}