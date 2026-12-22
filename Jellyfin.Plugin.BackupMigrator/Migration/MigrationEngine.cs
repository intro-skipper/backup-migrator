namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>What to change in a backup.</summary>
public sealed class MigrationSettings
{
    /// <summary>Gets the old → new path prefixes.</summary>
    public required IReadOnlyList<PathMapping> Mappings { get; init; }

    /// <summary>Gets the target installation's path separator, "/" or "\".</summary>
    public string TargetPathSeparator { get; init; } = "/";

    /// <summary>
    /// Gets a value indicating whether config/encoding.xml is dropped. It holds
    /// machine-specific ffmpeg and hardware acceleration settings; Jellyfin
    /// recreates it with defaults.
    /// </summary>
    public bool ResetEncodingSettings { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether config/network.xml is dropped. It holds
    /// ports, bind addresses, known proxies and the HTTPS certificate path, which
    /// rarely fit another machine; Jellyfin recreates it with defaults.
    /// </summary>
    public bool ResetNetworkSettings { get; init; }

    /// <summary>Returns a message describing why the settings are unusable, or null.</summary>
    public string? Validate()
    {
        if (TargetPathSeparator is not ("/" or "\\"))
        {
            return $"Target path separator must be / or \\, got \"{TargetPathSeparator}\".";
        }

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
        }

        return null;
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

    // Files whose content holds paths (step 1), relative to the working folder.
    private static readonly FileSet[] _pathFiles =
    [
        new("database", f => Ext(f, ".json")),
        new("config", f => Ext(f, ".xml")),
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
        var manifest = BackupArchive.Extract(backupZip, workDir, _log);
        cancellationToken.ThrowIfCancellationRequested();

        MigrateFolder(workDir, cancellationToken);

        _log.Info($"Writing migrated backup {outputZip}");
        BackupArchive.Create(workDir, outputZip, manifest);
        _log.Info("Migration complete.");
    }

    /// <summary>Migrates an extracted backup folder in place.</summary>
    public void MigrateFolder(string workDir, CancellationToken cancellationToken)
    {
        var baseItems = Path.Combine(workDir, "database", "BaseItems.json");
        var oldItems = File.Exists(baseItems) ? ItemIds.ReadBaseItems(baseItems) : null;

        _log.Info("Step 1: updating paths");
        var pathRewriter = new RootPathRewriter(_settings.Mappings, _settings.TargetPathSeparator, OnUnmatchedPath);
        foreach (var file in Collect(workDir, _pathFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RewriteContent(file, pathRewriter);
        }

        if (_unmatchedTotal > 0)
        {
            _log.Warn($"{_unmatchedTotal} path value(s) matched no mapping ({_unmatched.Count} shown above). Add a mapping if they should move.");
        }

        if (_settings.ResetEncodingSettings)
        {
            RemoveConfig(workDir, "encoding.xml");
        }

        if (_settings.ResetNetworkSettings)
        {
            RemoveConfig(workDir, "network.xml");
        }

        _log.Info("Step 2: computing item IDs");
        if (oldItems is null)
        {
            _log.Warn("database/BaseItems.json not found; item IDs are left unchanged.");
            return;
        }

        var ids = ItemIds.ComputeIdMaps(oldItems, ItemIds.ReadBaseItems(baseItems), _log);
        _log.Info($"{ids.Count} item ID(s) change.");
        if (ids.Count == 0)
        {
            return;
        }

        _log.Info("Step 3: updating item IDs in files and file names");
        var idMap = ids.AllFormats();
        var contentRewriter = new IdPathRewriter(idMap, _settings.TargetPathSeparator);
        var nameRewriter = new IdPathRewriter(idMap, "/");
        var renames = new List<(string From, string To)>();
        foreach (var file in Collect(workDir, _idFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RewriteContent(file, contentRewriter);

            // Only the part below the working folder is matched, so the folder's
            // own location can never be mistaken for an ID.
            var rel = Path.GetRelativePath(workDir, file).Replace('\\', '/');
            if (nameRewriter.TryReplaceIdInPath(rel, out var newRel))
            {
                renames.Add((file, Path.Combine(workDir, newRel.Replace('/', Path.DirectorySeparatorChar))));
            }
        }

        Rename(renames);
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

        foreach (var (temp, to) in staged)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(temp, to, overwrite: false);
        }

        _log.Info($"Renamed {renames.Count} file(s) named after an item ID.");
    }

    private void RewriteContent(string file, IStringRewriter rewriter)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        switch (ext)
        {
            case ".xml" or ".nfo":
                if (XmlTextRewriter.RewriteFile(file, rewriter) < 0)
                {
                    _log.Warn($"Not well-formed XML, left unchanged: {file}");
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

            case ".json":
                System.Text.Json.Nodes.JsonNode? node;
                try
                {
                    node = JsonText.Parse(File.ReadAllText(file));
                }
                catch (System.Text.Json.JsonException e)
                {
                    _log.Warn($"Not valid JSON, left unchanged: {file} ({e.Message})");
                    break;
                }

                if (JsonText.Rewrite(node, rewriter) > 0)
                {
                    File.WriteAllText(file, JsonText.Serialize(node));
                }

                break;
        }
    }

    private void RemoveConfig(string workDir, string name)
    {
        var file = Path.Combine(workDir, "config", name);
        if (File.Exists(file))
        {
            File.Delete(file);
            _log.Info($"Removed {name} (machine-specific; Jellyfin recreates it with defaults).");
        }
    }

    private void OnUnmatchedPath(string path)
    {
        _unmatchedTotal++;
        if (_unmatched.Count < MaxUnmatchedWarnings && _unmatched.Add(path))
        {
            _log.Warn($"No mapping for path: {path}");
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

    private static bool Ext(string file, string ext) => file.EndsWith(ext, StringComparison.OrdinalIgnoreCase);

    private static bool HasExtension(string file) => Path.GetFileName(file).Contains('.', StringComparison.Ordinal);

    private sealed record FileSet(string Dir, Func<string, bool> Include);
}
