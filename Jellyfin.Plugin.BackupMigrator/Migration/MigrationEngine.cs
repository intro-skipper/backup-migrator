using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>What to change in a backup.</summary>
public sealed class MigrationSettings
{
    /// <summary>Gets the old → new path prefixes.</summary>
    public required IReadOnlyList<PathMapping> Mappings { get; init; }

    /// <summary>Gets the target installation's path separator, "/" or "\".</summary>
    public string TargetPathSeparator { get; init; } = "/";

    /// <summary>
    /// Gets a value indicating whether config/encoding.xml is reset. It holds
    /// machine-specific ffmpeg and hardware acceleration settings.
    /// </summary>
    public bool ResetEncodingSettings { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether config/network.xml is reset. It holds
    /// ports, bind addresses, known proxies and the HTTPS certificate path, which
    /// rarely fit another machine.
    /// </summary>
    public bool ResetNetworkSettings { get; init; }

    /// <summary>
    /// Gets the names of data left out of the backup that is stored per item ID,
    /// for a warning when IDs change.
    /// </summary>
    public IReadOnlyList<string> ExcludedItemData { get; init; } = [];

    /// <summary>
    /// Gets the data folder to take the Intro Skipper plugin's databases from, or
    /// null to leave them out.
    /// </summary>
    public string? IntroSkipperDataPath { get; init; }

    /// <summary>Returns a message describing why the settings are unusable, or null.</summary>
    public string? Validate()
    {
        if (TargetPathSeparator is not ("/" or "\\"))
        {
            return $"Target path separator must be / or \\, got \"{TargetPathSeparator}\".";
        }

        var targets = new Dictionary<string, PathMapping>(StringComparer.Ordinal);
        foreach (var m in Mappings)
        {
            if (string.IsNullOrWhiteSpace(m.From) || string.IsNullOrWhiteSpace(m.To))
            {
                return $"Mapping \"{m.From}\" → \"{m.To}\": both source and target are required.";
            }

            // A relative source such as "." would match arbitrary strings, not paths.
            if (!PathUtil.LooksAbsolute(m.From) && !m.From.StartsWith('%'))
            {
                return $"Mapping source \"{m.From}\" must be an absolute path or a %Placeholder%.";
            }

            if (!PathUtil.IsAbsoluteFor(m.To, TargetPathSeparator) && !m.To.StartsWith('%'))
            {
                var style = TargetPathSeparator == "/" ? "Linux, Docker or macOS" : "Windows";
                return $"New path \"{m.To}\" for \"{m.From}\" is not an absolute {style} path. Correct it, choose the other path style, or remove the row.";
            }

            var from = MappingKey(m.From);
            if (targets.TryGetValue(from, out var other) && MappingKey(other.To) != MappingKey(m.To))
            {
                return $"\"{other.From}\" and \"{m.From}\" are the same folder but have different new paths.";
            }

            targets.TryAdd(from, m);
        }

        return null;

        static string MappingKey(string path)
        {
            var p = PathUtil.NormPath(path);
            return PathUtil.IsWindowsPath(path) || p.StartsWith("//", StringComparison.Ordinal) ? p.ToUpperInvariant() : p;
        }
    }
}

/// <summary>
/// Turns a Jellyfin full system backup into one for new paths: rewrites path
/// strings, recomputes the item IDs derived from them, and renames the files
/// and folders named after those IDs.
/// </summary>
internal sealed class MigrationEngine
{
    private const int MaxUnmatchedWarnings = 50;

    // Anything longer is text that only starts like a path.
    private const int MaxShownPath = 300;

    // Files whose content holds paths (step 1), relative to the working folder.
    private static readonly FileSet[] _pathFiles =
    [
        new("database", f => Ext(f, ".json")),
        new("config", f => Ext(f, ".xml") || Ext(f, ".json")),
        new(Path.Combine("config", "root"), HasExtension),
        new("metadata", f => Ext(f, ".nfo")),
        new("metadata-default", f => Ext(f, ".nfo")),
        new("root", HasExtension),
        new(Path.Combine("data", "collections"), f => Path.GetFileName(f) == "collection.xml"),
        new(Path.Combine("data", "playlists"), f => Path.GetFileName(f) == "playlist.xml"),
    ];

    // Files whose content or name may hold item IDs (step 3).
    private static readonly FileSet[] _idFiles =
    [
        new("database", _ => true),
        new("config", _ => true),
        new("metadata", _ => true),
        new("metadata-default", _ => true),
        new("root", _ => true),
        new("data", _ => true),
    ];

    private readonly MigrationSettings _settings;
    private readonly IMigrationLog _log;
    private readonly HashSet<string> _unmatched = new(StringComparer.Ordinal);
    private int _unmatchedTotal;

    public MigrationEngine(MigrationSettings settings, IMigrationLog log)
    {
        _settings = settings;
        _log = log;
    }

    /// <summary>Migrates the backup at <paramref name="backupZip"/> into <paramref name="outputZip"/>.</summary>
    public void Run(string backupZip, string workDir, string outputZip, CancellationToken cancellationToken)
    {
        if (_settings.Validate() is { } error)
        {
            throw new ArgumentException(error);
        }

        _log.Info("Extracting backup");
        var manifest = BackupArchive.Extract(backupZip, workDir, _log, cancellationToken);
        if (_settings.IntroSkipperDataPath is { } dataPath)
        {
            IntroSkipperData.Copy(dataPath, workDir, _log, cancellationToken);
        }

        MigrateFolder(workDir, cancellationToken);
        IntroSkipperData.AddEmptyLogs(workDir);

        _log.Info($"Writing migrated backup {outputZip}");
        BackupArchive.Create(workDir, outputZip, manifest, cancellationToken);
        _log.Info("Migration complete.");
    }

    /// <summary>Migrates an extracted backup folder in place.</summary>
    public void MigrateFolder(string workDir, CancellationToken cancellationToken)
    {
        var baseItems = Path.Combine(workDir, "database", "BaseItems.json");
        var oldItems = File.Exists(baseItems) ? ItemIds.ReadBaseItems(baseItems) : null;

        var oldMetadataPath = ReadSystemSetting(workDir, "MetadataPath");
        var source = new SourceFolders(ItemIds.FindProgramDataPath(oldItems ?? []), oldMetadataPath);

        _log.Info("Step 1: updating paths");
        var pathRewriter = new RootPathRewriter(_settings.Mappings, _settings.TargetPathSeparator, OnUnmatchedPath, source);
        foreach (var file in Collect(workDir, _pathFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RewriteContent(file, pathRewriter, cancellationToken);
        }

        if (_unmatchedTotal > 0)
        {
            _log.Warn($"{_unmatchedTotal} path value(s) matched no mapping ({_unmatched.Count} shown above). Add a mapping if they should move.");
        }

        var newMetadataPath = ReadSystemSetting(workDir, "MetadataPath");
        if (newMetadataPath.Length > 0 && Directory.Exists(Path.Combine(workDir, "metadata")))
        {
            _log.Warn(
                "Jellyfin restores metadata files into the metadata folder in use before the restore. "
                + $"If that is not {newMetadataPath}, move them there after restoring.");
        }

        if (_settings.ResetEncodingSettings)
        {
            ResetConfig(workDir, "encoding.xml", "EncodingOptions");
        }

        if (_settings.ResetNetworkSettings)
        {
            ResetConfig(workDir, "network.xml", "NetworkConfiguration");
        }

        _log.Info("Step 2: computing item IDs");
        if (oldItems is null)
        {
            _log.Warn("database/BaseItems.json not found; item IDs are left unchanged.");
            return;
        }

        var ids = ItemIds.ComputeIdMaps(
            oldItems,
            ItemIds.ReadBaseItems(baseItems),
            _log,
            oldMetadataPath,
            newMetadataPath,
            caseSensitiveIds: !IsOff(workDir, "EnableCaseSensitiveItemIds"),
            normalizedByNameIds: !IsOff(workDir, "EnableNormalizedItemByNameIds"));
        _log.Info($"{ids.Count} item ID(s) change.");
        if (ids.Count == 0)
        {
            return;
        }

        if (_settings.ExcludedItemData.Count > 0)
        {
            _log.Warn(
                $"Not in this backup: {string.Join(", ", _settings.ExcludedItemData)}. Item IDs change, so after restoring into this server "
                + "the existing files no longer belong to their items, and their content is missing until it is created again.");
        }

        if (ids.StaleIds.Count > 0)
        {
            RemoveStaleRows(Path.Combine(workDir, "database"), ids.StaleIds, cancellationToken);
        }

        _log.Info("Step 3: updating item IDs in files and file names");
        var idMap = ids.AllFormats();
        var contentRewriter = new IdPathRewriter(idMap, _settings.TargetPathSeparator);
        var nameRewriter = new IdPathRewriter(idMap, "/");
        var renames = new List<(string From, string To)>();
        foreach (var file in Collect(workDir, _idFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RewriteContent(file, contentRewriter, cancellationToken);

            // Only the part below the working folder is matched, so the folder's
            // own location can never be mistaken for an ID.
            var rel = Path.GetRelativePath(workDir, file).Replace(Path.DirectorySeparatorChar, '/');
            if (nameRewriter.TryReplaceIdInPath(rel, out var newRel))
            {
                renames.Add((file, Path.Combine(workDir, newRel.Replace('/', Path.DirectorySeparatorChar))));
            }
        }

        Rename(renames);
        IntroSkipperData.UpdateIds(workDir, ids.GuidDashed, _log, cancellationToken);
    }

    // Moves every file to a temporary name first, then to its final name, so a
    // file whose new ID is another item's old ID (two libraries swapped) never
    // overwrites a file that has not moved yet.
    private void Rename(List<(string From, string To)> renames)
    {
        var staged = new List<(string Temp, string To)>(renames.Count);
        foreach (var (from, to) in renames)
        {
            var temp = from + ".migrating";
            File.Move(from, temp);
            staged.Add((temp, to));
        }

        // No item in the backup owns a file that is still in the way: every new ID
        // belongs to one item, whose files were just moved aside. It is left over
        // from when the media was at that path before; restoring never deletes.
        var replaced = 0;
        foreach (var (temp, to) in staged)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            replaced += File.Exists(to) ? 1 : 0;
            File.Move(temp, to, overwrite: true);
        }

        if (replaced > 0)
        {
            _log.Info($"Replaced {replaced} file(s) left over from an earlier migration.");
        }

        _log.Info($"Renamed {renames.Count} file(s) named after an item ID.");
    }

    // Removes leftover items with everything stored about them, so the current
    // item can take over the ID.
    private void RemoveStaleRows(string databaseDir, HashSet<Guid> staleIds, CancellationToken cancellationToken)
    {
        string[] itemKeys = ["Id"];
        string[] referenceKeys = ["ItemId", "ParentItemId", "ParentId", "ChildId"];
        foreach (var file in Directory.EnumerateFiles(databaseDir, "*.json"))
        {
            if (!JsonText.IsArray(file))
            {
                continue;
            }

            var keys = Path.GetFileName(file) == "BaseItems.json" ? itemKeys : referenceKeys;
            JsonText.RewriteArray(file, row => row is JsonObject obj && keys.Any(k => IsStale(obj[k])) ? null : 0, cancellationToken);
        }

        _log.Info($"Removed {staleIds.Count} outdated item(s) from an earlier metadata folder.");

        bool IsStale(JsonNode? node)
            => node is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var id) && staleIds.Contains(id);
    }

    private void RewriteContent(string file, IStringRewriter rewriter, CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        switch (ext)
        {
            case ".xml" or ".nfo":
                if (XmlTextRewriter.RewriteFile(file, rewriter) < 0)
                {
                    _log.Warn($"Not well-formed XML or not in its declared encoding, left unchanged: {file}");
                }

                break;

            case ".mblink":
                // A shortcut to a library folder: the file holds just the path.
                var link = File.ReadAllText(file);
                var trimmed = link.Trim();
                if (rewriter.TryRewrite(trimmed, out var newLink))
                {
                    File.WriteAllText(file, link.Replace(trimmed, newLink, StringComparison.Ordinal));
                }

                break;

            // The database tables. Other files are small, and edited by hand, so they
            // are read whole to keep their layout.
            case ".json" when IsTable(file):
                try
                {
                    JsonText.RewriteArray(file, row => JsonText.Rewrite(row, rewriter), cancellationToken);
                }
                catch (Exception e) when (e is JsonException or ArgumentException)
                {
                    _log.Warn($"Not valid JSON, left unchanged: {file} ({e.Message})");
                }

                break;

            case ".json":
                var json = File.ReadAllText(file);
                JsonNode? node;
                int modified;
                try
                {
                    node = JsonText.Parse(json);
                    modified = JsonText.Rewrite(node, rewriter);
                }
                catch (Exception e) when (e is JsonException or ArgumentException)
                {
                    _log.Warn($"Not valid JSON, left unchanged: {file} ({e.Message})");
                    break;
                }

                if (modified > 0)
                {
                    // Config files are edited by hand, so keep them readable.
                    File.WriteAllText(file, JsonText.Serialize(node, indented: json.Contains('\n', StringComparison.Ordinal)));
                }

                break;
        }
    }

    // A setting from system.xml, or "" when it has its default.
    private string ReadSystemSetting(string workDir, string name)
    {
        var file = Path.Combine(workDir, "config", "system.xml");
        if (!File.Exists(file))
        {
            return string.Empty;
        }

        try
        {
            return XDocument.Load(file).Root?.Element(name)?.Value.Trim() ?? string.Empty;
        }
        catch (XmlException e)
        {
            _log.Warn($"Cannot read {name} from system.xml, assuming the default: {e.Message}");
            return string.Empty;
        }
    }

    private bool IsOff(string workDir, string name)
        => string.Equals(ReadSystemSetting(workDir, name), "false", StringComparison.OrdinalIgnoreCase);

    // Jellyfin's restore never deletes files, so leaving the file out would keep
    // the settings of the server that is restored into. Jellyfin uses the default
    // for every setting missing from the file.
    private void ResetConfig(string workDir, string name, string rootElement)
    {
        var dir = Path.Combine(workDir, "config");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name), $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<{rootElement} />\n");
        _log.Info($"Reset {name} to Jellyfin's defaults.");
    }

    private void OnUnmatchedPath(string path)
    {
        _unmatchedTotal++;
        if (_unmatched.Count < MaxUnmatchedWarnings && _unmatched.Add(path))
        {
            _log.Warn($"No mapping for path: {(path.Length <= MaxShownPath ? path : path[..MaxShownPath] + "…")}");
        }
    }

    private static List<string> Collect(string workDir, FileSet[] sets)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<string>();
        foreach (var set in sets)
        {
            var dir = Path.Combine(workDir, set.Dir);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (set.Include(file) && seen.Add(file))
                {
                    files.Add(file);
                }
            }
        }

        return files;
    }

    private static bool IsTable(string file)
        => Path.GetFileName(Path.GetDirectoryName(file)) == "database" && JsonText.IsArray(file);

    private static bool Ext(string file, string ext) => file.EndsWith(ext, StringComparison.OrdinalIgnoreCase);

    private static bool HasExtension(string file) => Path.GetFileName(file).Contains('.', StringComparison.Ordinal);

    private sealed record FileSet(string Dir, Func<string, bool> Include);
}
