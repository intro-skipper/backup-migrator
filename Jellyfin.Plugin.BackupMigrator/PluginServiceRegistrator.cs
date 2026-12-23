using Jellyfin.Plugin.BackupMigrator.Mcp;
using Jellyfin.Plugin.BackupMigrator.Migration;
using Jellyfin.Plugin.BackupMigrator.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.BackupMigrator;

/// <summary>Registers the plugin's services.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<MigrationRunner>();
        serviceCollection.AddSingleton<SuggestionProvider>();
        serviceCollection.AddSingleton(_ => new McpAccess());
        serviceCollection.AddSingleton<McpTools>();
        serviceCollection.AddSingleton<McpServer>();
        serviceCollection.AddHostedService<WorkFolderCleanup>();

        // Jellyfin restores a backup right after this, before any service starts.
        var paths = serviceCollection.Select(s => s.IsKeyedService ? null : s.ImplementationInstance).OfType<IApplicationPaths>().FirstOrDefault();
        if (paths is not null)
        {
            try
            {
                IntroSkipperData.PrepareForRestore(paths.DataPath, TimeSpan.FromSeconds(15));
            }
            catch (SqliteException)
            {
                // A damaged database must not disable this plugin; Intro Skipper repairs its own.
            }
        }
    }
}
