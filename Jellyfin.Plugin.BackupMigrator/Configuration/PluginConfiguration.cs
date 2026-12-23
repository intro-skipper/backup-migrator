using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.BackupMigrator.Configuration;

/// <summary>
/// Remembers the last mappings, so the page shows them again after a reload or
/// a failed run.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the saved mappings.</summary>
    public SavedMapping[] Mappings { get; set; } = [];

    /// <summary>
    /// Gets or sets the target installation's path separator. Until one is saved
    /// it is this server's, which fits a move on the same machine.
    /// </summary>
    public string TargetPathSeparator { get; set; } = Path.DirectorySeparatorChar.ToString();

    /// <summary>
    /// Gets or sets the full path of the last migrated backup, so it can still be
    /// downloaded or restored after a server restart.
    /// </summary>
    public string LastOutputPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the mappings the last migrated backup was made with.</summary>
    public SavedMapping[] LastOutputMappings { get; set; } = [];

    /// <summary>
    /// Gets or sets the path separator of the last migrated backup's target. It is
    /// empty for a backup made before this was recorded.
    /// </summary>
    public string LastOutputSeparator { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the SHA-256 hash of the key for the MCP endpoint, in hex. The
    /// endpoint is off while it is empty.
    /// </summary>
    public string McpKeyHash { get; set; } = string.Empty;

    /// <summary>Gets or sets when the MCP key stops working, in UTC.</summary>
    public DateTime McpKeyExpires { get; set; }

    /// <summary>Gets or sets a value indicating whether the MCP key may start and cancel migrations.</summary>
    public bool McpAllowStart { get; set; }

    /// <summary>Gets or sets how many migrations the MCP key has started.</summary>
    public int McpStarts { get; set; }
}

/// <summary>One saved from → to mapping (XML-serialisable).</summary>
public class SavedMapping
{
    /// <summary>Gets or sets the old path prefix.</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>Gets or sets the new path prefix.</summary>
    public string To { get; set; } = string.Empty;
}
