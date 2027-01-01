namespace Builder.Extensions.Lsp;

/// <summary>
/// The server program a language server extension depends on, which it downloads and verifies
/// itself. The host draws the setup dialog from this and remembers which installation to start.
/// </summary>
public interface ILanguageServerTool
{
    /// <summary>The program's short name, as the user would know it.</summary>
    string Name { get; }

    /// <summary>The exact program and version that setup installs.</summary>
    string PackageDescription { get; }

    /// <summary>Where it is downloaded from.</summary>
    string Source { get; }

    /// <summary>What else the program needs in order to run.</summary>
    string Requirements { get; }

    /// <summary>What the user accepts by installing it.</summary>
    string InstallTerms { get; }

    /// <summary>A permanent file name, in the settings folder, that records the installation.</summary>
    string PathFileName { get; }

    bool IsSupported { get; }

    /// <summary>The installed program's full path, or null.</summary>
    string? Discover(string settingsDirectory);

    /// <summary>Downloads, verifies and installs the program, and returns its full path.</summary>
    /// <param name="reinstall">Replace an installation that is already there.</param>
    Task<string> InstallAsync(string settingsDirectory, bool reinstall, CancellationToken cancellation);
}
