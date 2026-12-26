using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Builder.Core;

if (args is ["--interrupt-save", var interruptedPath, var childRecovery])
{
    var original = TextDocument.Open(interruptedPath);
    original.WithText("draft").SaveReplacing(interruptedPath, original, (stage, backup) =>
    {
        if (stage != SaveStage.AfterWrite) return;
        Console.WriteLine(backup);
        Environment.Exit(42);
    }, childRecovery);
    return 1;
}

var root = Directory.CreateTempSubdirectory("builder-core-").FullName;
var recovery = OperatingSystem.IsWindows()
    ? Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        $"Builder.Core.Tests-{Guid.NewGuid():N}")).FullName
    : root;
try
{
    var tests = new (string Name, Action Run)[]
    {
        ("Search reports filenames first and uses UTF-16 buffer coordinates", WorkspaceSearchTests.FilesAndContents),
        ("Search caps and batches results only marking actual overflow", WorkspaceSearchTests.Limits),
        ("Search streams sparse content hits before completing the scan", WorkspaceSearchTests.SparseHitsStreamBeforeCompletion),
        ("Search crops snippets around the matching source span", WorkspaceSearchTests.Snippets),
        ("Search skips unsupported and vanished file matches", WorkspaceSearchTests.SkippedContent),
        ("Search honors cancellation during reporting", WorkspaceSearchTests.Cancellation),
        ("Search catalogs only in-scope files and builds fresh snapshots", WorkspaceSearchTests.Scope),
        ("Search does not follow redirected paths", WorkspaceSearchTests.RedirectedPaths),
        ("Search applies scoped gitignore patterns and negations", WorkspaceSearchTests.IgnoreRules),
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
        ("Handles empty and read-only long-line files; rejects binary and oversized files", () =>
        {
            var path = Path.Combine(root, "limits.txt");
            File.WriteAllBytes(path, []);
            var document = TextDocument.Open(path);
            Check(document.LineCount == 1 && document.GetLine(0).IsEmpty, "Empty document has one blank line");
            File.WriteAllBytes(path, [65, 0, 66]);
            Reject(() => TextDocument.Open(path), "Reject binary controls");
            File.WriteAllBytes(path, [0xFF, 0xFF]);
            Reject(() => TextDocument.Open(path), "Reject invalid UTF-8");
            var boundary = new string('a', 32_768);
            Check(!document.WithText(boundary).HasLongLines, "The editable line limit is inclusive");
            Reject(() => document.WithText(boundary + "b"), "An edit cannot exceed the editable line limit");
            var longLine = boundary + "\t世界👩‍💻e\u0301";
            File.WriteAllText(path, "short\r\n" + longLine + "\u2028end");
            var longDocument = TextDocument.Open(path);
            Check(longDocument.HasLongLines && longDocument.LineCount == 3 && longDocument.GetLine(1).SequenceEqual(longLine),
                "The reader preserves the entire over-limit line and surrounding line endings");
            var blocks = longDocument.GetLongLineBlocks(1)!;
            Check(blocks[0].Start == 0 && blocks[^1].End == longLine.Length &&
                blocks.Zip(blocks.Skip(1), (left, right) => left.End == right.Start && left.Cell + left.Cells == right.Cell).All(value => value) &&
                blocks[^1].Cells == 8, "Blocks preserve source offsets and display cells for tabs and joined graphemes");
            using (var input = File.OpenRead(path))
                Reject(() => TextDocument.ReadForAnalysis(input, default), "Background analysis retains the original line limit");
            Reject(() => longDocument.WithText("replacement"), "An opened long-line document is read-only");
            using (var stream = File.Create(path)) stream.SetLength(8 * 1024 * 1024 + 1);
            Reject(() => TextDocument.Open(path), "Reject oversized file");
        }),
    };
    var windows = new (string Name, Action Run)[]
    {
        ("Saves exact BOM and line endings, and refuses changed or missing files", () =>
        {
            var path = Path.Combine(root, "save.txt");
            const string before = "one\r\n🏔\t two\nthree\r";
            const string after = "one\r\n🌱\t two\nthree\r";
            var encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            File.WriteAllText(path, before, encoding);
            var original = TextDocument.Open(path);
            var modified = original.WithText(after);
            modified.SaveReplacing(path, original);
            Check(File.ReadAllBytes(path).SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(after))), "Preserves exact UTF-32 BE bytes and mixed endings");
            var next = modified.WithText(before);
            File.WriteAllText(path, after, new UTF8Encoding(true));
            var error = SaveError(() => next.SaveReplacing(path, modified));
            Check(error.Message.Contains("changed on disk", StringComparison.Ordinal), "Reports a byte-level conflict");
            Check(File.ReadAllText(path) == after && File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "Conflicting encoding change remains intact");
            File.Delete(path);
            SaveError(() => next.SaveReplacing(path, modified));
            Check(!File.Exists(path), "Does not recreate a missing file");
        }),
        ("Leaves an unchanged document and its timestamp alone", () =>
        {
            var path = Path.Combine(root, "unchanged.txt");
            File.WriteAllText(path, "unchanged");
            File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 2, 3, 4, 0, DateTimeKind.Utc));
            var stamp = File.GetLastWriteTimeUtc(path);
            var original = TextDocument.Open(path);
            original.SaveReplacing(path, original);
            Check(File.GetLastWriteTimeUtc(path) == stamp, "No-op must not replace the file");
        }),
        ("Windows save preserves the original file identity", () =>
        {
            var path = Path.Combine(root, "identity.txt");
            var link = Path.Combine(root, "identity-link.txt");
            File.WriteAllText(path, "old");
            Check(CreateHardLink(link, path, IntPtr.Zero), $"Create hard-link fixture: {Marshal.GetLastPInvokeError()}");
            var original = TextDocument.Open(path);
            original.WithText("new content").SaveReplacing(path, original);
            Check(File.ReadAllText(link) == "new content", "Saving writes the original file rather than exchanging its directory entry");
        }),
        ("Refuses to save into a byte-identical replacement hard link", () =>
        {
            var path = Path.Combine(root, "opened-before-replacement.txt");
            var moved = Path.Combine(root, "moved-original.txt");
            var unrelated = Path.Combine(root, "unrelated-with-same-bytes.txt");
            File.WriteAllText(path, "same bytes");
            File.WriteAllText(unrelated, "same bytes");
            var original = TextDocument.Open(path);
            var edited = original.WithText("unsaved draft");
            File.Move(path, moved);
            Check(CreateHardLink(path, unrelated, IntPtr.Zero), $"Create replacement hard link: {Marshal.GetLastPInvokeError()}");

            var error = SaveError(() => edited.SaveReplacing(path, original));
            Check(error.Message.Contains("replaced on disk", StringComparison.Ordinal), "Reports a file identity conflict");
            Check(new[] { path, moved, unrelated }.All(file => File.ReadAllText(file) == "same bytes"),
                "The original and both names for the replacement remain unchanged");
            Check(edited.Text == "unsaved draft", "The draft remains available");
        }),
        ("Denies default-stream writers and deletion, but retains concurrent alternate-stream writes", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var folder = Directory.CreateDirectory(Path.Combine(root, "acl"));
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var parentAcl = folder.GetAccessControl();
            parentAcl.AddAccessRule(new FileSystemAccessRule(everyone,
                FileSystemRights.ReadAndExecute | FileSystemRights.DeleteSubdirectoriesAndFiles,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(parentAcl);
            var path = Path.Combine(folder.FullName, "document.txt");
            File.WriteAllText(path, "old");
            var file = new FileInfo(path);
            var dacl = file.GetAccessControl(AccessControlSections.Access);
            Check(HasAllowRule(dacl, everyone), "Fixture inherits a broad reader ACL");
            var created = file.CreationTimeUtc;
            File.WriteAllText(path + ":metadata", "also old");
            var replacement = Path.Combine(folder.FullName, "replacement.txt");
            File.WriteAllText(replacement, "unexpected");
            var control = Path.Combine(folder.FullName, "control.txt");
            File.WriteAllText(control, "control");
            using (File.Open(control, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                Check(PosixReplace(replacement, control) == 0, "Fixture can replace a file that shares deletion");
            File.WriteAllText(replacement, "unexpected");
            using (var alternate = File.Open(path + ":metadata", FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                var original = TextDocument.Open(path);
                var inspected = false;
                original.WithText("draft").SaveReplacing(path, original, (stage, backup) =>
                {
                    if (stage != SaveStage.BackedUp) return;
                    inspected = true;
                    Check(Path.GetDirectoryName(backup) == recovery, "Recovery is outside the editable source directory");
                    SaveError(() => File.ReadAllBytes(backup));
                    SaveError(() => File.ReadAllBytes(path));
                    SaveError(() => { using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
                    SaveError(() => File.Move(path, path + ".moved"));
                    SaveError(() => File.Delete(path));
                    SaveError(() => Directory.Move(folder.FullName, folder.FullName + ".moved"));
                    var posixError = PosixReplace(replacement, path);
                    Check(posixError is 5 or 32, $"POSIX replacement is denied while the default stream is locked: {posixError}");
                    alternate.Write("also new"u8);
                    alternate.Flush(flushToDisk: true);
                }, recovery);
                Check(inspected, "Reached the write boundary with both real handles open");
            }
            Check(File.ReadAllText(path) == "draft", "Updated the default stream");
            Check(File.ReadAllText(path + ":metadata") == "also new", "Concurrent alternate-stream changes survive");
            Check(new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access)
                == dacl.GetSecurityDescriptorSddlForm(AccessControlSections.Access), "Retained the original DACL");
            Check(File.GetCreationTimeUtc(path) == created, "Retained creation timestamp");
            Check(!RecoveryFiles(recovery).Any(), "Verified success removes the recovery copy");
        }),
        ("Rejects a recovery path under an ancestor that grants DELETE_CHILD", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var folder = Directory.CreateDirectory(Path.Combine(recovery, "deletable"));
            var leaf = folder.CreateSubdirectory("protected-leaf");
            var permissions = folder.GetAccessControl();
            permissions.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
            folder.SetAccessControl(permissions);
            var path = Fixture("unsafe-recovery.txt");
            var original = TextDocument.Open(path);
            var error = SaveError(() => original.WithText("draft").SaveReplacing(path, original, null, leaf.FullName));
            Check(error.Message.Contains("private save recovery", StringComparison.Ordinal), "Refused the unsafe ancestor");
            Check(File.ReadAllText(path) == "old" && !RecoveryFiles(leaf.FullName).Any(), "No write or backup in the unsafe namespace");
        }),
        ("Refuses redirected and alternate-stream destinations and redirected recovery", () =>
        {
            var path = Fixture("regular.txt");
            File.WriteAllText(path + ":metadata", "old");
            var original = TextDocument.Open(path);
            SaveError(() => original.WithText("draft").SaveReplacing(path + ":metadata", original));
            var junction = Path.Combine(recovery, "redirected");
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{root}\"")
                { UseShellExecute = false, RedirectStandardOutput = true })!;
            Check(mklink.WaitForExit(5_000) && mklink.ExitCode == 0, "Created a directory junction fixture");
            try
            {
                SaveError(() => original.WithText("draft").SaveReplacing(Path.Combine(junction, "regular.txt"), original));
                SaveError(() => original.WithText("draft").SaveReplacing(path, original, null, junction));
                var outside = Path.Combine(root, "must-not-create.txt");
                var rejected = false;
                try { TextDocument.CreateEmpty().WithText("unsaved draft").SaveNew(Path.Combine(junction, Path.GetFileName(outside))); }
                catch (IOException) { rejected = true; }
                Check(rejected && !File.Exists(outside), "First save must reject a junction without creating a file outside it");
                Check(File.ReadAllText(path) == "old" && File.ReadAllText(path + ":metadata") == "old", "Both streams remain untouched");
                Check(!RecoveryFiles(root).Any(), "Did not write through a redirected recovery directory");
            }
            finally { Directory.Delete(junction); }
        }),

        ("Restores exact previous bytes after failure following write and truncate", () =>
        {
            var path = Path.Combine(root, "fault.txt");
            File.WriteAllText(path, "original longer than draft", Encoding.BigEndianUnicode);
            var bytes = File.ReadAllBytes(path);
            var original = TextDocument.Open(path);
            var report = SaveError(() => original.WithText("draft").SaveReplacing(path, original, (stage, _) =>
            {
                if (stage == SaveStage.AfterWrite) throw new IOException("Injected failure after write and truncate");
            }, recovery));
            Check(report.Message.StartsWith("Injected", StringComparison.Ordinal), "Reports the write failure");
            Check(File.ReadAllBytes(path).SequenceEqual(bytes) && !RecoveryFiles(recovery).Any(), "Restored the original bytes and removed the backup");
        }),
        ("Retains and reports private recovery when rollback cannot finish", () =>
        {
            var path = Fixture("rollback-failure.txt");
            var original = TextDocument.Open(path);
            var report = SaveError(() => original.WithText("draft").SaveReplacing(path, original, (stage, _) =>
            {
                if (stage != SaveStage.BackedUp) throw new IOException($"Injected {stage} failure");
            }, recovery));
            var backup = RecoveryFiles(recovery).Single();
            try
            {
                Check(report.Message.Contains(backup, StringComparison.Ordinal), "Reports recovery location");
                CheckRecovery(backup, path, "old"u8);
            }
            finally { File.Delete(backup); }
        }),
        ("Abrupt exit after writing leaves the file entry and durable private recovery", () =>
        {
            var path = Fixture("interrupted.txt", "old long text");
            File.WriteAllText(path + ":metadata", "keep");
            var backup = InterruptSave(path, recovery);
            try
            {
                Check(File.ReadAllText(path) == "draft", "Exit occurred after actual mutation");
                Check(File.ReadAllText(path + ":metadata") == "keep", "Original entry and alternate stream still exist");
                CheckRecovery(backup, path, "old long text"u8);
            }
            finally { File.Delete(backup); }
        }),
        ("Saves a Windows document beyond MAX_PATH", () =>
        {
            var path = Path.Combine(root, new string('a', 150), new string('b', 100), "document.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "old");
            var original = TextDocument.Open(path);
            original.WithText("draft").SaveReplacing(path, original);
            Check(File.ReadAllText(path) == "draft", "Handle-bound write honors the long path");
        }),
    };
    var failures = 0;
    foreach (var test in tests.Concat(OperatingSystem.IsWindows() ? windows :
        [("Rejects save before touching paths outside Windows", (Action)(() =>
        {
            var path = Fixture("unsupported.txt");
            var original = TextDocument.Open(path);
            var error = SaveError(() => original.WithText("draft").SaveReplacing("\0", original));
            Check(error.Message.Contains("only supports saving on Windows", StringComparison.Ordinal), "Explicit platform refusal precedes path validation");
            Check(File.ReadAllText(path) == "old" && !RecoveryFiles(root).Any(), "Unsupported platform left the fixture intact");
            if (OperatingSystem.IsLinux())
            {
                var fifo = Path.Combine(root, "pipe");
                using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", fifo) { UseShellExecute = false })!;
                Check(mkfifo.WaitForExit(5_000) && mkfifo.ExitCode == 0, "Created a FIFO without opening it");
                var save = Task.Run(() => SaveError(() => original.WithText("draft").SaveReplacing(fifo, original)));
                Check(save.Wait(5_000) && save.Result.Message == error.Message, "Rejected the FIFO without blocking on an open");
            }
        }))]))
    {
        try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
        catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {test.Name}: {error}"); }
    }
    return failures == 0 ? 0 : 1;

    string Fixture(string name, string text = "old")
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, text);
        return path;
    }
}
finally
{
    if (recovery != root) Directory.Delete(recovery, recursive: true);
    Directory.Delete(root, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

[DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool CreateHardLink(string link, string existing, IntPtr reserved);

static int PosixReplace(string replacement, string target)
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    using var file = new FileInfo(replacement).Create(FileMode.Open, FileSystemRights.FullControl,
        FileShare.None, 1, FileOptions.None, new FileSecurity());
    var name = Encoding.Unicode.GetBytes(target + '\0');
    var lengthOffset = 2 * IntPtr.Size;
    var nameOffset = lengthOffset + sizeof(uint);
    var info = new byte[nameOffset + name.Length];
    BitConverter.TryWriteBytes(info, 3u); // REPLACE_IF_EXISTS | POSIX_SEMANTICS
    BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), (uint)(name.Length - sizeof(char)));
    name.CopyTo(info, nameOffset);
    return SetFileInformationByHandle(file.SafeFileHandle, 22, info, (uint)info.Length) ? 0 : Marshal.GetLastPInvokeError();
}

[DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, byte[] info, uint size);

static IEnumerable<string> RecoveryFiles(string folder) => Directory.EnumerateFiles(folder, ".builder-recovery-*.json");

static IOException SaveError(Action action)
{
    try { action(); }
    catch (IOException error) { return error; }
    throw new Exception("Expected a save error");
}

static void CheckRecovery(string backup, string destination, ReadOnlySpan<byte> original)
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    using var identity = WindowsIdentity.GetCurrent();
    var acl = new FileInfo(backup).GetAccessControl();
    var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
    Check(acl.AreAccessRulesProtected && rules.Count == 1 && rules[0] is FileSystemAccessRule rule &&
        !rule.IsInherited && rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(identity.User),
        "The retained recovery file grants access only to the saving user");
    var record = JsonSerializer.Deserialize<DocumentSave.Recovery>(File.ReadAllBytes(backup))!;
    Check(record.Destination == destination, "Recovery identifies the exact destination");
    Check(record.PreviousBytes.AsSpan().SequenceEqual(original) && record.Sha256 == Convert.ToHexString(SHA256.HashData(original)),
        "Recovery retains the exact previous bytes and their digest");
}

static string InterruptSave(string path, string recovery)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("--interrupt-save");
    start.ArgumentList.Add(path);
    start.ArgumentList.Add(recovery);
    using var process = Process.Start(start)!;
    if (!process.WaitForExit(15_000))
    {
        process.Kill();
        process.WaitForExit();
        throw new Exception("Interrupted-save fixture did not exit");
    }
    Check(process.ExitCode == 42, "Child exited without unwinding the save");
    var backup = process.StandardOutput.ReadToEnd().TrimEnd();
    Check(backup == RecoveryFiles(recovery).Single(), "Located the recovery file after child exit");
    return backup;
}

static bool HasAllowRule(FileSystemSecurity permissions, SecurityIdentifier user)
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    foreach (FileSystemAccessRule rule in permissions.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        if (rule.IdentityReference.Equals(user) && rule.AccessControlType == AccessControlType.Allow) return true;
    return false;
}

static void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new Exception(message);
}
