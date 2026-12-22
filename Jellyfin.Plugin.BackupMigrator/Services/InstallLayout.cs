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
    private static readonly InstallLayout _debian = new(
        "Debian/Ubuntu package", "/", "/var/lib/jellyfin", "/etc/jellyfin", "/var/cache/jellyfin", "/var/log/jellyfin");

    /// <summary>Gets the known layouts, as listed in README.md.</summary>
    public static IReadOnlyList<InstallLayout> All { get; } =
    [
        new("Docker, official image (jellyfin/jellyfin)", "/", "/config", "/config/config", "/cache", "/config/log"),
        new("Docker, linuxserver.io image", "/", "/config/data", "/config", "/config/cache", "/config/log"),
        _debian,
        new(
            "Windows installer",
            @"\",
            @"C:\ProgramData\Jellyfin\Server",
            @"C:\ProgramData\Jellyfin\Server\config",
            @"C:\ProgramData\Jellyfin\Server\cache",
            @"C:\ProgramData\Jellyfin\Server\log"),
    ];

    /// <summary>Guesses how the running server was installed.</summary>
    public static string GuessCurrent(string data, string config)
        => Guess(
            data,
            config,
            OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                || Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is not null
                || File.Exists("/.dockerenv")
                || File.Exists("/run/.containerenv"),
            File.Exists("/etc/debian_version"));

    /// <summary>
    /// Guesses the install from the data and config directories, which together
    /// identify a layout. The cache and log directories are often moved on their own.
    /// </summary>
    internal static string Guess(string data, string config, string system, bool isContainer, bool isDebian)
    {
        var comparison = system == "Windows" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var match = All.FirstOrDefault(l => string.Equals(l.Data, data, comparison) && string.Equals(l.Config, config, comparison));

        // Packages for other distributions use the same directories.
        if (match == _debian && !isDebian)
        {
            return "Linux package";
        }

        return match?.Name ?? (isContainer ? "Container with custom directories" : system + " with custom directories");
    }
}
