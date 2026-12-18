using System.IO;
using System.Runtime.InteropServices;

namespace Builder.Windows.Extensions;

internal static class NativeGrammarLibrary
{
    internal const string PowerShell = "Builder.PowerShell.Native.dll";
    internal const string WebScript = "Builder.WebScript.Native.dll";
    internal const string Go = "Builder.Go.Native.dll";
    private static readonly Lazy<nint> PowerShellModule = new(() => Load(PowerShell));
    private static readonly Lazy<nint> WebScriptModule = new(() => Load(WebScript));
    private static readonly Lazy<nint> GoModule = new(() => Load(Go));

    static NativeGrammarLibrary() => NativeLibrary.SetDllImportResolver(typeof(NativeGrammarLibrary).Assembly,
        (name, _, _) => name switch { PowerShell => PowerShellModule.Value, WebScript => WebScriptModule.Value, Go => GoModule.Value, _ => 0 });

    internal static void EnsureResolver() { }

    // Shared ABI for the Tree-sitter 0.25.10 runtime bundled by both native libraries.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Node { private uint c0, c1, c2, c3; private nint id, tree; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Cursor { private nint tree, id; private uint c0, c1, c2; }

    internal static string NormalizeLineEndings(string source)
    {
        char[]? normalized = null;
        for (var i = source.IndexOf('\r'); i >= 0; i = source.IndexOf('\r', i + 1))
            if (i + 1 == source.Length || source[i + 1] != '\n') (normalized ??= source.ToCharArray())[i] = '\n';
        return normalized is null ? source : new(normalized);
    }

    private static nint Load(string library)
    {
        const uint SearchDllLoadDirectory = 0x100;
        const uint SearchSystem32 = 0x800;
        var module = LoadLibraryExW(Path.Combine(AppContext.BaseDirectory, library), 0,
            SearchDllLoadDirectory | SearchSystem32);
        // Returning zero would retry the default loader, including untrusted search paths.
        return module != 0 ? module : throw new DllNotFoundException(library);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);
}
