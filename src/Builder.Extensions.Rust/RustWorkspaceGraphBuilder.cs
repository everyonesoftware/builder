using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Builder.Extensions.Api;
using Builder.Extensions.Files;
using Microsoft.Win32.SafeHandles;
using Tomlyn;
using Tomlyn.Model;

namespace Builder.Extensions.Rust;

// A bounded, read-only metadata producer. Does not launch any process or read parent Cargo inputs.
[SupportedOSPlatform("windows")]
internal static class RustWorkspaceGraphBuilder
{
    internal sealed class Rejected(string message) : ExtensionRejectedException(message);

    internal static RustWorkspaceGraph Build(string root, LocalFile.Identity approvedIdentity, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            if (!LocalFile.IsLocalPath(root)) throw Reject("Open a local Cargo workspace root.");
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!LocalFile.IsLocalPath(root)) throw Reject("Open a local Cargo workspace root other than the drive root.");
            if (root.Length > 1024) throw Reject("The selected Cargo workspace path is too long.");
            using var pins = LocalFile.PinDirectoryPath(root, approvedIdentity);
            using var scan = new Scan(root, cancellation);
            return scan.Build();
        }
        catch (Exception error) when (error is not Rejected && error is (IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException))
        {
            throw Reject("A project input was unreadable, redirected, or changed. Reopen the approved workspace and retry.");
        }
    }

    private static Rejected Reject(string reason) => new("Rust workspace analysis unavailable: " + reason);

    private sealed class Scan(string root, CancellationToken cancellation) : IDisposable
    {
        private const int MaxCrates = 64;
        private const int MaxManifestBytes = 32 * 1024;
        private const int MaxTotalManifestBytes = 512 * 1024;
        private const int MaxEntries = 8192;
        private const int MaxPinnedDirectories = 512;
        private const int MaxSourceFileBytes = 2 * 1024 * 1024;
        private const int MaxTotalSourceBytes = 32 * 1024 * 1024;
        private const int MaxPathLength = 1024;
        private const int MaxDepth = 32;
        private readonly Dictionary<string, Package> packages = new(StringComparer.Ordinal);
        private readonly HashSet<string> visiting = new(StringComparer.Ordinal);
        private readonly HashSet<string> pinnedDirectories = new(StringComparer.Ordinal) { root };
        private readonly HashSet<string> configurationChecked = new(StringComparer.Ordinal);
        private readonly List<IDisposable> pins = [];
        private readonly HashSet<LocalFile.Identity> manifestIdentities = [];
        private readonly HashSet<string> packageNames = new(StringComparer.OrdinalIgnoreCase);
        private string? canonicalRoot;
        private int manifestsBytes, sourceBytes, entries, crateCount;

        internal RustWorkspaceGraph Build()
        {
            CheckConfiguration(root);
            var doc = ReadManifest(root);
            CheckKeys(doc, "root manifest", "workspace", "package", "dependencies");
            var workspace = Table(doc, "workspace") ?? throw Reject("The selected Cargo.toml must declare [workspace], so Cargo cannot select an unapproved parent workspace.");
            CheckKeys(workspace, "[workspace]", "members", "resolver");
            if (workspace.ContainsKey("resolver") && Text(workspace, "resolver") is not ("1" or "2" or "3"))
                throw Reject("Unsupported Cargo workspace resolver.");
            if (doc.ContainsKey("package")) Visit(root, doc);
            else if (doc.ContainsKey("dependencies")) throw Reject("A virtual Cargo workspace cannot declare package dependencies.");
            if (workspace.TryGetValue("members", out var members))
            {
                if (members is not TomlArray list || list.Count > MaxCrates) throw Reject("Expected a bounded [workspace].members array of explicit directories.");
                var declared = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in list)
                {
                    if (member is not string spelling) throw Reject("Expected [workspace].members entries to be relative directory paths.");
                    var dir = Resolve(root, spelling, allowParent: false);
                    if (!declared.Add(dir)) throw Reject("Duplicate Cargo workspace member.");
                    if (dir != root || !packages.ContainsKey(root)) Visit(dir);
                }
            }
            if (crateCount == 0) throw Reject("The Cargo workspace has no supported library or binary targets.");

            var order = packages.Values.OrderBy(p => p.Directory, StringComparer.Ordinal).ToArray();
            var libraries = new Dictionary<string, int>(StringComparer.Ordinal);
            int next = 0;
            foreach (var package in order)
            {
                if (package.Library is not null) libraries.Add(package.Directory, next++);
                if (package.Binary is not null) ++next;
            }
            var crates = ImmutableArray.CreateBuilder<RustWorkspaceCrate>(crateCount);
            foreach (var package in order)
            {
                var deps = package.Dependencies.OrderBy(d => d.Name, StringComparer.Ordinal)
                    .Select(d => new RustWorkspaceDependency(d.Name, libraries[d.Directory])).ToImmutableArray();
                var source = new RustWorkspaceSource([Path.GetDirectoryName(package.Library ?? package.Binary)!], []);
                if (package.Library is not null)
                    crates.Add(new(package.CrateName, package.Library, package.Edition, true, source, deps));
                if (package.Binary is not null)
                {
                    var binaryDeps = package.Library is null ? deps : deps.Add(new(package.CrateName, libraries[package.Directory]));
                    if (package.Library is not null && deps.Any(d => d.Name == package.CrateName))
                        throw Reject("A dependency alias conflicts with the package's own library name.");
                    crates.Add(new(package.Name, package.Binary, package.Edition, true, source, binaryDeps));
                }
            }
            return new(crates.MoveToImmutable(), canonicalRoot!);
        }

        private Package Visit(string directory, TomlTable? rootManifest = null)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!visiting.Add(directory)) throw Reject("Cargo path dependencies form a cycle.");
            try
            {
                if (packages.TryGetValue(directory, out var existing)) return existing;
                if (packages.Count + visiting.Count > MaxCrates) throw Reject("The Cargo workspace exceeds the package limit.");
                for (var parent = directory == root ? root : Path.GetDirectoryName(directory)!; parent != root; parent = Path.GetDirectoryName(parent)!)
                    if (Exists(Path.Combine(parent, "Cargo.toml"))) throw Reject("An intermediate Cargo manifest makes workspace membership ambiguous.");
                var doc = rootManifest ?? ReadManifest(directory);
                if (rootManifest is null) CheckKeys(doc, "member manifest", "package", "dependencies");
                var package = Table(doc, "package") ?? throw Reject("Each Cargo member and path dependency must declare [package].");
                CheckKeys(package, "[package]", "name", "version", "edition", "publish", "description", "license", "authors", "rust-version");
                var name = Name(Text(package, "name"));
                if (!packageNames.Add(name)) throw Reject("Duplicate Cargo package names are not supported.");
                if (!NumericVersion(Text(package, "version"), 3)) throw Reject("Only simple major.minor.patch package versions are supported.");
                var edition = package.ContainsKey("edition") ? Text(package, "edition") : "2015";
                if (edition is not ("2015" or "2018" or "2021" or "2024")) throw Reject("Unsupported Cargo package edition.");
                ValidateMetadata(package);
                foreach (var unsupported in new[] { "build.rs", "examples", "tests", "benches" })
                    if (Exists(Path.Combine(directory, unsupported))) throw Reject("Cargo build scripts and additional target directories are not supported.");
                var source = Path.Combine(directory, "src");
                Pin(source);
                if (Exists(Path.Combine(source, "bin"))) throw Reject("Additional Cargo binaries in src/bin are not supported.");
                var lib = Path.Combine(source, "lib.rs");
                var bin = Path.Combine(source, "main.rs");
                string? library = null, binary = null;
                ScanSource(source, 0, (entry, handle) =>
                {
                    if (entry == lib) library = CanonicalPath(entry, handle);
                    else if (entry == bin) binary = CanonicalPath(entry, handle);
                    else if (entry.Equals(lib, StringComparison.OrdinalIgnoreCase) || entry.Equals(bin, StringComparison.OrdinalIgnoreCase))
                        throw Reject("Expected case-sensitive conventional target names in src.");
                });
                if (library is null && binary is null) throw Reject("Each package needs conventional src/lib.rs or src/main.rs.");
                crateCount += (library is null ? 0 : 1) + (binary is null ? 0 : 1);
                if (crateCount > MaxCrates) throw Reject("The Cargo workspace exceeds the crate target limit.");

                var dependencies = ImmutableArray.CreateBuilder<Dependency>();
                var aliases = new HashSet<string>(StringComparer.Ordinal);
                if (Table(doc, "dependencies") is { } deps)
                {
                    if (deps.Count > MaxCrates) throw Reject("A package exceeds the Cargo dependency limit.");
                    foreach (var (key, val) in deps)
                    {
                        var alias = CrateName(Name(key));
                        if (!aliases.Add(alias)) throw Reject("Cargo dependency aliases collide after normalizing hyphens.");
                        if (val is not TomlTable dep) throw Reject("Only in-tree Cargo path dependencies are supported (no registry or git dependencies).");
                        CheckKeys(dep, "Cargo dependency (only path and package are supported)", "path", "package");
                        var dependencyDir = Resolve(directory, Text(dep, "path"), allowParent: true);
                        var dependency = Visit(dependencyDir);
                        var expectedName = dep.ContainsKey("package") ? Name(Text(dep, "package")) : key;
                        if (dependency.Name != expectedName || dependency.Library is null)
                            throw Reject("A Cargo dependency does not match the declared package name and a library target.");
                        dependencies.Add(new(alias, dependencyDir));
                    }
                }
                var result = new Package(directory, name, CrateName(name), edition, library, binary, dependencies.ToImmutable());
                packages.Add(directory, result);
                return result;
            }
            finally { visiting.Remove(directory); }
        }

        private TomlTable ReadManifest(string directory)
        {
            var path = Path.Combine(directory, "Cargo.toml");
            var handle = OpenFile(path, out var identity);
            pins.Add(handle);
            if (directory == root) canonicalRoot = Path.GetDirectoryName(CanonicalPath(path, handle));
            if (!manifestIdentities.Add(identity)) throw Reject("Multiple Cargo manifest paths refer to the same file.");
            var length = handle.Length;
            if (length > MaxManifestBytes || manifestsBytes + length > MaxTotalManifestBytes)
                throw Reject("Cargo manifests exceed the analysis byte budget.");
            manifestsBytes += (int)length;
            var buffer = new byte[(int)length];
            handle.ReadExactly(buffer);
            cancellation.ThrowIfCancellationRequested();
            var text = new UTF8Encoding(false, true).GetString(buffer);
            // Bound recursive parser and model construction before handing it untrusted text.
            // Count conservatively even inside strings/comments. The actual syntax is parsed by Tomlyn.
            int opening = 0, dots = 0;
            foreach (var ch in text)
            {
                if (ch is '[' or '{' && ++opening > 128 || ch == '.' && ++dots > 128)
                    throw Reject("Cargo TOML exceeds the syntax complexity budget.");
                if (ch == '\n') dots = 0;
            }
            if (!Toml.TryToModel<TomlTable>(text, out var model, out _) || model is null)
                throw Reject("A Cargo.toml is not valid supported TOML.");
            return model;
        }

        private string Resolve(string start, string spelling, bool allowParent)
        {
            if (spelling is "" || spelling.Length > MaxPathLength || Path.IsPathRooted(spelling))
                throw Reject("Cargo members and dependency paths must be relative to the selected workspace.");
            var path = start;
            var parts = spelling.Split('/', '\\');
            if (parts.Length > MaxDepth) throw Reject("A Cargo path is too deep.");
            var descend = false;
            foreach (var part in parts)
            {
                cancellation.ThrowIfCancellationRequested();
                if (part == ".") continue;
                if (part == "..")
                {
                    if (!allowParent || path == root) throw Reject("A Cargo path escapes the approved workspace.");
                    if (descend) throw Reject("Cargo paths must not traverse back out of a named directory.");
                    path = Path.GetDirectoryName(path)!;
                    continue;
                }
                if (!SafeComponent(part)) throw Reject("Cargo paths must use explicit directories, not globs, device names or alternate streams.");
                path = Path.Combine(path, part);
                descend = true;
            }
            if (path != root)
            {
                var current = root;
                foreach (var component in path[(root.Length + 1)..].Split(Path.DirectorySeparatorChar))
                {
                    cancellation.ThrowIfCancellationRequested();
                    current = Path.Combine(current, component);
                    Pin(current);
                    CheckConfiguration(current);
                }
            }
            return path;
        }

        private void CheckConfiguration(string directory)
        {
            if (!configurationChecked.Add(directory)) return;
            foreach (var marker in new[] { ".cargo", "rust-analyzer.toml", "rust-project.json", "rust-toolchain", "rust-toolchain.toml" })
                if (Exists(Path.Combine(directory, marker))) throw Reject("Local Cargo, rust-analyzer and toolchain overrides are not supported.");
        }

        private void ScanSource(string directory, int depth, Action<string, FileStream> sourceFile)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth > MaxDepth) throw Reject("A Rust source directory is too deep.");
            CheckConfiguration(directory);
            if (Exists(Path.Combine(directory, "Cargo.toml"))) throw Reject("Nested Cargo manifests under a source root are not supported.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellation.ThrowIfCancellationRequested();
                if (++entries > MaxEntries) throw Reject("The Rust workspace exceeds the source entry limit.");
                if (!SafeComponent(Path.GetFileName(entry)) || entry.Length > MaxPathLength)
                    throw Reject("A Rust source entry has an unsupported path.");
                var flags = File.GetAttributes(entry);
                if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                    throw Reject("A Rust source entry is redirected or not a regular local entry.");
                if (flags.HasFlag(FileAttributes.Directory))
                {
                    Pin(entry);
                    ScanSource(entry, depth + 1, sourceFile);
                }
                else
                {
                    using var handle = OpenFile(entry, out _);
                    var bytes = handle.Length;
                    if (bytes > MaxSourceFileBytes || sourceBytes + bytes > MaxTotalSourceBytes)
                        throw Reject("Rust source exceeds the analysis byte budget.");
                    sourceBytes += (int)bytes;
                    var extension = Path.GetExtension(entry);
                    if (extension == ".rs") sourceFile(entry, handle);
                    else if (extension.Equals(".rs", StringComparison.OrdinalIgnoreCase))
                        throw Reject("Rust source files must use the conventional .rs extension.");
                }
            }
        }

        private static string CanonicalPath(string path, FileStream handle) =>
            LocalFile.FinalPath(path, handle.SafeFileHandle) ?? throw Reject("A Rust input's final path could not be verified.");

        private void Pin(string path)
        {
            if (!pinnedDirectories.Add(path)) return;
            if (pinnedDirectories.Count > MaxPinnedDirectories || path.Length > MaxPathLength)
                throw Reject("The Rust workspace exceeds the directory budget.");
            pins.Add(LocalFile.PinDirectory(path));
        }

        private static FileStream OpenFile(string path, out LocalFile.Identity identity)
        {
            var handle = LocalFile.TryOpen(path, out var id, ignoreCase: false, pin: true);
            if (handle is not null && id is { } value && GetFileStandardInfo(handle.SafeFileHandle, 1, out var info, (uint)Marshal.SizeOf<FileStandardInfo>()) && info.NumberOfLinks == 1)
            {
                identity = value;
                return handle;
            }
            handle?.Dispose();
            throw Reject("A Rust input is missing, locked, redirected, or hard-linked.");
        }

        private static bool Exists(string path)
        {
            // Do not treat access errors as safe absence. All parents were already pinned.
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool SafeComponent(string part) => part.Length is > 0 and <= 120 && part[^1] is not ('.' or ' ') &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ') && !DosDevice(part.Split('.')[0].TrimEnd());

        private static bool DosDevice(string stem) => stem.ToUpperInvariant() switch
        {
            "CON" or "PRN" or "AUX" or "NUL" => true,
            { Length: 4 } name when (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(name[3]) => true,
            _ => false,
        };

        private static TomlTable? Table(TomlTable table, string key) => !table.TryGetValue(key, out var value) ? null :
            value as TomlTable ?? throw Reject($"Cargo {key} must be a TOML table.");

        private static string Text(TomlTable table, string key) => table.TryGetValue(key, out var value) && value is string s ? s :
            throw Reject($"Cargo {key} must be a literal string (workspace inheritance is not supported).");

        private static void CheckKeys(TomlTable table, string context, params string[] keys)
        {
            foreach (var key in table.Keys)
                if (!keys.Contains(key, StringComparer.Ordinal)) throw Reject($"Unsupported field in Cargo {context}.");
        }

        private static string Name(string name) => name.Length is > 0 and <= 64 && char.IsAsciiLetter(name[0]) &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? name : throw Reject("Unsupported Cargo package or dependency name.");
        private static string CrateName(string name) => name.Replace('-', '_');
        private static bool NumericVersion(string value, int components)
        {
            var parts = value.Split('.');
            return parts.Length == components && parts.All(p => p.Length > 0 && (p.Length == 1 || p[0] != '0') &&
                p.All(char.IsAsciiDigit) && ulong.TryParse(p, out _));
        }

        private static void ValidateMetadata(TomlTable table)
        {
            foreach (var key in new[] { "description", "license", "rust-version" })
                if (table.ContainsKey(key)) _ = Text(table, key);
            if (table.TryGetValue("publish", out var publish) && publish is not false)
                throw Reject("Only publish = false is supported.");
            if (table.TryGetValue("authors", out var authors) && (authors is not TomlArray list || list.Any(a => a is not string)))
                throw Reject("Cargo authors must be literal strings.");
        }

        public void Dispose()
        {
            for (var i = pins.Count - 1; i >= 0; --i) pins[i].Dispose();
        }
    }

    private sealed record Package(string Directory, string Name, string CrateName, string Edition, string? Library, string? Binary,
        ImmutableArray<Dependency> Dependencies);
    private sealed record Dependency(string Name, string Directory);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileStandardInfo(SafeFileHandle file, int kind, out FileStandardInfo info, uint size);
}
