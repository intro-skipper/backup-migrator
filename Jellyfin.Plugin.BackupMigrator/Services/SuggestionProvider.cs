using Jellyfin.Plugin.BackupMigrator.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.LiveTv;

namespace Jellyfin.Plugin.BackupMigrator.Services;

/// <summary>Collects the paths to offer as mapping sources.</summary>
public sealed class SuggestionProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationPaths _paths;
    private readonly IServerConfigurationManager _config;

    public SuggestionProvider(ILibraryManager libraryManager, IServerApplicationPaths paths, IServerConfigurationManager config)
    {
        _libraryManager = libraryManager;
        _paths = paths;
        _config = config;
    }

    /// <summary>Returns the server's folders and the settings of the last run.</summary>
    public SuggestionsDto Get()
    {
        var libraries = _libraryManager.GetVirtualFolders()
            .SelectMany(f => (f.Locations ?? []).Select(l => new LibraryFolderDto(f.Name, l)))
            .ToList();

        // The directories in use, however they were set: command line, environment
        // variable, system.xml (cache) or default. They are listed even when nested,
        // because the target may keep them apart (Docker: /config/config, Debian:
        // /etc/jellyfin).
        ServerFolderDto[] serverFolders =
        [
            new("Data", "JELLYFIN_DATA_DIR", _paths.ProgramDataPath),
            new("Config", "JELLYFIN_CONFIG_DIR", _paths.ConfigurationDirectoryPath),
            new("Cache", "JELLYFIN_CACHE_DIR", _paths.CachePath),
            new("Log", "JELLYFIN_LOG_DIR", _paths.LogDirectoryPath),
        ];
        var liveTv = _config.GetConfiguration("livetv") as LiveTvOptions;
        var otherFolders = Migration.PathUtil.Uncovered(
            [
                _paths.InternalMetadataPath,
                liveTv?.RecordingPath,
                liveTv?.MovieRecordingPath,
                liveTv?.SeriesRecordingPath,
            ],
            libraries.Select(l => l.Path).Concat(serverFolders.Select(f => f.Path)));
        var config = Plugin.Instance?.Configuration;
        return new SuggestionsDto
        {
            ServerFolders = serverFolders,
            CurrentInstall = InstallLayout.GuessCurrent(_paths.ProgramDataPath, _paths.ConfigurationDirectoryPath),
            InstallLayouts = InstallLayout.All,
            Libraries = libraries,
            OtherFolders = otherFolders,
            HasIntroSkipperData = Migration.IntroSkipperData.GetSize(_paths.DataPath) > 0,
            SavedMappings = config?.Mappings.Select(m => new Migration.PathMapping(m.From, m.To)).ToList() ?? [],
            TargetPathSeparator = config?.TargetPathSeparator ?? Path.DirectorySeparatorChar.ToString(),
        };
    }
}
