using Jellyfin.Plugin.BackupMigrator.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.BackupMigrator;

/// <summary>
/// Moves a Jellyfin server to new media or data paths through a migrated full
/// system backup.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the current plugin instance.</summary>
    public static Plugin? Instance { get; private set; }

    public override string Name => "Backup Migrator";

    public override Guid Id => Guid.Parse("3c1d85ae-c868-43ec-b655-817ffa440cf7");

    public override string Description => "Rewrites paths and item IDs in a full system backup so it can be restored at new paths.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EnableInMainMenu = true,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            },
        ];
    }
}
