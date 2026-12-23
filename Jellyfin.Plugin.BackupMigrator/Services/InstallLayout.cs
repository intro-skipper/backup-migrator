namespace Jellyfin.Plugin.BackupMigrator.Services;

/// <summary>The default server directories of one way to install Jellyfin.</summary>
/// <param name="Name">The name shown to the user.</param>
/// <param name="Separator">The path separator, "/" or "\".</param>
/// <param name="Data">The default JELLYFIN_DATA_DIR.</param>
/// <param name="Config">The default JELLYFIN_CONFIG_DIR.</param>
/// <param name="Cache">The default JELLYFIN_CACHE_DIR.</param>
/// <param name="Log">The default JELLYFIN_LOG_DIR.</param>
public sealed record InstallLayout(string Name, string Separator, string Data, string Config, string Cache, string Log)
{
    private static readonly InstallLayout _official = new(
        "Docker, official image (jellyfin/jellyfin)", "/", "/config", "/config/config", "/cache", "/config/log");

    private static readonly InstallLayout _linuxServer = new(
        "Docker, linuxserver.io image", "/", "/config/data", "/config", "/config/cache", "/config/log");

    private static readonly InstallLayout _windows = new(
        "Windows installer",
        @"\",
        @"C:\ProgramData\Jellyfin\Server",
        @"C:\ProgramData\Jellyfin\Server\config",
        @"C:\ProgramData\Jellyfin\Server\cache",
        @"C:\ProgramData\Jellyfin\Server\log");

    private static readonly InstallLayout _debian = new(
        "Debian/Ubuntu package", "/", "/var/lib/jellyfin", "/etc/jellyfin", "/var/cache/jellyfin", "/var/log/jellyfin");

    /// <summary>Gets the known layouts, as listed in README.md.</summary>
    public static IReadOnlyList<InstallLayout> All { get; } =
    [
        _official,
        _linuxServer,
        _debian,
        _windows,
    ];

    /// <summary>Guesses how the running server was installed.</summary>
    public static string GuessCurrent(string data, string config)
        => Guess(
            data,
            config,
            OperatingSystem.IsWindows() ? "Windows"
                : OperatingSystem.IsMacOS() ? "macOS"
                : OperatingSystem.IsLinux() ? "Linux"
                : OperatingSystem.IsFreeBSD() ? "FreeBSD"
                : "Unknown system",
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                || Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is not null
                || File.Exists("/.dockerenv")
                || File.Exists("/run/.containerenv"),
            Environment.GetEnvironmentVariable("WEBUI_PORTS") is not null,
            File.Exists("/etc/debian_version") ? "Debian"
                : File.Exists("/etc/alpine-release") ? "Alpine"
                : File.Exists("/etc/arch-release") ? "Arch"
                : null,
            UsesDefaultDirectories(data, config));

    /// <summary>
    /// Guesses the install from the data and config directories, which together
    /// identify a layout. The cache and log directories are often moved on their own.
    /// </summary>
    /// <param name="data">The server's data directory.</param>
    /// <param name="config">The server's config directory.</param>
    /// <param name="system">The operating system's name.</param>
    /// <param name="isContainer">Whether the server runs in a container.</param>
    /// <param name="hasWebUiPorts">Whether WEBUI_PORTS is set, which the hotio image does.</param>
    /// <param name="distribution">"Debian" (or derived from it), "Alpine", "Arch", or null for any other system.</param>
    /// <param name="usesDefaults">Whether the directories are the ones Jellyfin picks when none are set.</param>
    internal static string Guess(
        string data, string config, string system, bool isContainer, bool hasWebUiPorts, string? distribution, bool usesDefaults)
    {
        // hotio uses the same directories as linuxserver.io, so its variable has to decide first.
        if (isContainer && hasWebUiPorts)
        {
            return "Docker, hotio image";
        }

        // No macOS layout is known, so its directories say nothing about the install.
        if (system == "macOS")
        {
            return system;
        }

        // The server keeps a trailing separator from its environment variables or arguments.
        data = Path.TrimEndingDirectorySeparator(data);
        config = Path.TrimEndingDirectorySeparator(config);

        var comparison = system == "Windows" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var match = All.FirstOrDefault(l => string.Equals(l.Data, data, comparison) && string.Equals(l.Config, config, comparison));

        // Rebuilds such as nyanmisaka/jellyfin keep the official directories and variables.
        if (isContainer && match == _official)
        {
            return "Docker, official image or a rebuild of it";
        }

        if (isContainer && match == _linuxServer)
        {
            return _linuxServer.Name;
        }

        // binhex and clion007 share their directories but not their base image.
        if (isContainer && (data, config) == ("/config/data", "/config/config") && distribution is "Arch" or "Alpine")
        {
            return distribution == "Arch" ? "Docker, binhex image" : "Docker, clion007 image";
        }

        if (match == _debian || match == _windows)
        {
            // Packages for other distributions use the same directories.
            var name = match == _debian && distribution != "Debian" ? "Linux package" : match.Name;
            return isContainer ? name + " in a container" : name;
        }

        return (isContainer ? "Container" : system) + (usesDefaults ? " with default directories" : " with custom directories");
    }

    // Mirrors StartupHelpers.CreateApplicationPaths in Jellyfin: the per-user folders a portable build
    // uses. Unix keeps the config in its own folder unless the data directory already has one.
    internal static bool UsesDefaultDirectories(string data, string config)
    {
        data = Path.TrimEndingDirectorySeparator(data);
        config = Path.TrimEndingDirectorySeparator(config);
        var defaultData = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "jellyfin");
        var defaultUnixConfig = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "jellyfin");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(data, defaultData, comparison)
            && (string.Equals(config, Path.Join(defaultData, "config"), comparison)
                || (!OperatingSystem.IsWindows() && config == defaultUnixConfig));
    }
}
