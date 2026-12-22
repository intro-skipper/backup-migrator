using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>
/// Unpacks a Jellyfin full system backup into a working folder and packs the
/// migrated folder back into a backup.
/// </summary>
/// <remarks>
/// ZIP layout (Jellyfin's BackupService) → working folder:
/// Config/ → config/, Root/ → root/, Database/ → database/,
/// Data/metadata/ → metadata/, Data/metadata-default/ → metadata-default/,
/// Data/ → data/ (everything else).
/// </remarks>
internal static class BackupArchive
{
    public const string ManifestName = "manifest.json";

    // ZIP prefix → working folder name. More specific prefixes come first.
    private static readonly (string Prefix, string Local)[] _layout =
    [
        ("Data/metadata-default/", "metadata-default"),
        ("Data/metadata/", "metadata"),
        ("Config/", "config"),
        ("Root/", "root"),
        ("Database/", "database"),
        ("Data/", "data"),
    ];

    /// <summary>
    /// Empties <paramref name="workDir"/>, extracts the backup into it and returns
    /// the backup's manifest.
    /// </summary>
    public static JsonObject Extract(string zipPath, string workDir, IMigrationLog log, CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var manifest = ReadManifest(zip);
        log.Info($"Backup from Jellyfin {manifest["ServerVersion"]} (engine {manifest["BackupEngineVersion"]}), created {manifest["DateCreated"]}");

        if (Directory.Exists(workDir))
        {
            Directory.Delete(workDir, true);
        }

        // The folder holds the unpacked database with password hashes and tokens.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(workDir);
        }
        else
        {
            Directory.CreateDirectory(workDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var root = Path.GetFullPath(workDir) + Path.DirectorySeparatorChar;

        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace(Path.DirectorySeparatorChar, '/');
            if (name == ManifestName || name.EndsWith('/'))
            {
                continue;
            }

            var local = MapEntry(name);
            if (local is null)
            {
                log.Warn($"No mapping for ZIP entry \"{name}\", skipping.");
                continue;
            }

            // Reject entries such as "Config/../../x" that would escape the folder.
            var target = Path.GetFullPath(Path.Combine(root, local));
            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                log.Warn($"Unsafe ZIP entry path \"{name}\", skipping.");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
            if (!OperatingSystem.IsWindows())
            {
                // Extracting applies the permissions from the archive; a read-only
                // file could not be rewritten.
                File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        return manifest;
    }

    /// <summary>
    /// Packs <paramref name="workDir"/> into a backup at <paramref name="zipPath"/>,
    /// carrying over <paramref name="manifest"/> with a fresh creation date. The
    /// archive is written next to the target and moved into place only when it
    /// is complete.
    /// </summary>
    public static void Create(string workDir, string zipPath, JsonObject manifest, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var temp = zipPath + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var outManifest = (JsonObject)manifest.DeepClone();
                outManifest["DateCreated"] = DateTimeOffset.UtcNow.ToString("O");
                var manifestEntry = zip.CreateEntry(ManifestName);
                using (var writer = new StreamWriter(manifestEntry.Open()))
                {
                    writer.Write(outManifest.ToJsonString());
                }

                foreach (var (prefix, local) in _layout)
                {
                    var dir = Path.Combine(workDir, local);
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');
                        zip.CreateEntryFromFile(file, prefix + rel, CompressionLevel.Fastest);
                    }
                }
            }

            File.Move(temp, zipPath, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static JsonObject ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("manifest.json not found; not a Jellyfin backup.");
        using var stream = entry.Open();
        return JsonNode.Parse(stream) as JsonObject ?? throw new InvalidDataException("manifest.json is not a JSON object.");
    }

    private static string? MapEntry(string name)
    {
        foreach (var (prefix, local) in _layout)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return Path.Combine(local, name[prefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            }
        }

        return null;
    }
}
