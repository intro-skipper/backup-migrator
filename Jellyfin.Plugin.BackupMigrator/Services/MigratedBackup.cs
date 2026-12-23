using Jellyfin.Plugin.BackupMigrator.Migration;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.BackupMigrator.Services;

/// <summary>A migrated backup and the server it was made for.</summary>
/// <param name="Path">The full path of the file.</param>
/// <param name="Mappings">The mappings it was made with.</param>
/// <param name="Separator">The target's path separator; empty when an earlier version of the plugin made the backup and did not record its target.</param>
internal sealed record MigratedBackup(string Path, IReadOnlyList<PathMapping> Mappings, string Separator)
{
    /// <summary>
    /// Gets an ID that tells this backup from any later one, so that nobody restores
    /// another backup than the one they were shown.
    /// </summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Returns why the backup must not be restored into this server, or null.</summary>
    public string? FindProblemHere(IApplicationPaths paths)
    {
        if (Separator.Length == 0)
        {
            return "An earlier version of this plugin made this backup, so its target is unknown. Run the migration again to restore it here.";
        }

        if (Separator != System.IO.Path.DirectorySeparatorChar.ToString())
        {
            return $"This backup is for another server: it uses {(Separator == "/" ? "Linux" : "Windows")} paths.";
        }

        // These do not change with a restore: this server would keep using its own,
        // while the backup expects the target's.
        var rewriter = new RootPathRewriter(Mappings, Separator, _ => { });
        foreach (var (name, path) in new[] { ("data", paths.ProgramDataPath), ("config", paths.ConfigurationDirectoryPath) })
        {
            if (rewriter.TryRewrite(path, out var target) && !IsSame(path, target))
            {
                return $"This backup is for another server: its {name} directory is {target}, but this server uses {path}.";
            }
        }

        var missing = Mappings
            .Where(m => !IsSame(m.From, m.To) && !m.To.StartsWith('%') && !System.IO.Path.Exists(m.To))
            .Select(m => m.To)
            .ToList();
        return missing.Count == 0 ? null : $"This backup needs folders that do not exist on this server: {string.Join(", ", missing)}.";
    }

    private static bool IsSame(string a, string b)
        => string.Equals(
            PathUtil.NormPath(a),
            PathUtil.NormPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
