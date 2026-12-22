using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>The BaseItems.json columns needed to recompute item IDs.</summary>
/// <param name="Id">The item ID as exported (a .NET Guid string).</param>
/// <param name="Type">The item's .NET type name.</param>
/// <param name="Path">The item's path, possibly virtual (%AppDataPath%/...).</param>
public sealed record BaseItemRow(string Id, string Type, string Path);

/// <summary>
/// Old → new item IDs in every string format Jellyfin stores them in.
/// </summary>
/// <remarks>
/// Jellyfin hashes to an MD5 and wraps the bytes in a .NET <see cref="Guid"/>,
/// whose string form swaps the first eight bytes. Both orders occur on disk:
/// .NET format in the database and metadata folder names, raw MD5 order in a
/// few older places.
/// </remarks>
public sealed class ItemIdMaps
{
    /// <summary>Gets .NET Guid "D" format (database IDs).</summary>
    public Dictionary<string, string> GuidDashed { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets .NET Guid "N" format (metadata folder names).</summary>
    public Dictionary<string, string> GuidPlain { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets raw MD5 byte order, with dashes.</summary>
    public Dictionary<string, string> RawDashed { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets raw MD5 byte order, 32 hex characters.</summary>
    public Dictionary<string, string> RawPlain { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the number of items whose ID changes.</summary>
    public int Count => GuidDashed.Count;

    /// <summary>Returns all formats merged into one lookup for path rewriting.</summary>
    public Dictionary<string, string> AllFormats()
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var map in new[] { RawDashed, RawPlain, GuidDashed, GuidPlain })
        {
            foreach (var (k, v) in map)
            {
                all[k] = v;
            }
        }

        return all;
    }

    internal void Add(Guid oldId, Guid newId)
    {
        GuidDashed[oldId.ToString("D")] = newId.ToString("D");
        GuidPlain[oldId.ToString("N")] = newId.ToString("N");
        var oldRaw = Convert.ToHexStringLower(oldId.ToByteArray());
        var newRaw = Convert.ToHexStringLower(newId.ToByteArray());
        RawPlain[oldRaw] = newRaw;
        RawDashed[Dash(oldRaw)] = Dash(newRaw);
    }

    private static string Dash(string s) => $"{s[..8]}-{s[8..12]}-{s[12..16]}-{s[16..20]}-{s[20..]}";
}

/// <summary>
/// Recomputes item IDs the way Jellyfin's LibraryManager.GetNewItemIdInternal does.
/// </summary>
internal static class ItemIds
{
    public const string AggregateFolderType = "MediaBrowser.Controller.Entities.AggregateFolder";

    /// <summary>Reads Id, Type and Path of every row in a BaseItems.json export.</summary>
    public static List<BaseItemRow> ReadBaseItems(string file)
    {
        using var stream = File.OpenRead(file);
        using var doc = JsonDocument.Parse(stream);
        var rows = new List<BaseItemRow>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            rows.Add(new BaseItemRow(Str(el, "Id"), Str(el, "Type"), Str(el, "Path")));
        }

        return rows;

        static string Str(JsonElement el, string name)
            => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
    }

    /// <summary>
    /// Derives ProgramDataPath from the AggregateFolder row, whose path is always
    /// ProgramDataPath + "/root". Returns "" when there is no such row.
    /// </summary>
    public static string FindProgramDataPath(IEnumerable<BaseItemRow> rows)
    {
        foreach (var r in rows)
        {
            if (r.Type != AggregateFolderType)
            {
                continue;
            }

            var p = r.Path.TrimEnd('/', '\\');
            var i = p.LastIndexOfAny(['/', '\\']);
            if (i > 0 && p[(i + 1)..] == "root")
            {
                return p[..i];
            }
        }

        return string.Empty;
    }

    /// <summary>Mirrors LibraryManager.GetNewItemIdInternal.</summary>
    public static Guid JellyfinItemId(string itemType, string key, string programDataPath, bool lower)
    {
        if (programDataPath.Length > 0 && key.StartsWith(programDataPath, StringComparison.Ordinal))
        {
            key = key[programDataPath.Length..].TrimStart('/', '\\').Replace('/', '\\');
        }

        if (lower)
        {
            key = key.ToLowerInvariant();
        }

        return new Guid(MD5.HashData(Encoding.Unicode.GetBytes(itemType + key)));
    }

    /// <summary>
    /// Compares rows from before and after the path rewrite and returns the IDs
    /// that change. An item is only remapped when its old ID is exactly what
    /// Jellyfin computes from its old path; IDs derived from anything else
    /// (series ID + season number, names, ...) are left alone.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two items would end up with the same ID.</exception>
    public static ItemIdMaps ComputeIdMaps(IReadOnlyList<BaseItemRow> oldRows, IReadOnlyList<BaseItemRow> newRows, IMigrationLog log)
    {
        var oldPdp = FindProgramDataPath(oldRows);
        var newPdp = FindProgramDataPath(newRows);
        if (oldPdp.Length == 0 || newPdp.Length == 0)
        {
            log.Warn("AggregateFolder not found; cannot detect ProgramDataPath. Paths under it may get wrong IDs.");
        }
        else
        {
            log.Info($"ProgramDataPath: {oldPdp} → {newPdp}");
        }

        var newPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in newRows)
        {
            newPaths.TryAdd(r.Id, r.Path);
        }

        var changes = new Dictionary<Guid, Guid>();
        var notDerived = 0;
        foreach (var row in oldRows)
        {
            // %AppDataPath% / %MetadataPath% paths are hashed with the expanded
            // path, which moves with the data directory, so their IDs never change.
            if (row.Path.Length == 0 || row.Path.StartsWith('%'))
            {
                continue;
            }

            if (!newPaths.TryGetValue(row.Id, out var newPath) || newPath.Length == 0 || newPath.StartsWith('%'))
            {
                continue;
            }

            if (!Guid.TryParse(row.Id, out var oldId))
            {
                log.Warn($"Malformed item ID, skipping: {row.Id}");
                continue;
            }

            // Which key variant produced the old ID (EnableCaseSensitiveItemIds may
            // have been off)? Apply the same one to the new path.
            bool lower;
            if (oldId == JellyfinItemId(row.Type, row.Path, oldPdp, false))
            {
                lower = false;
            }
            else if (oldId == JellyfinItemId(row.Type, row.Path, oldPdp, true))
            {
                lower = true;
            }
            else
            {
                notDerived++;
                continue;
            }

            var newId = JellyfinItemId(row.Type, newPath, newPdp, lower);
            if (newId != oldId)
            {
                changes[oldId] = newId;
            }
        }

        log.Info($"{notDerived} item(s) kept their ID because it is not derived from their path.");

        // Two items ending up with one ID would clash on restore, e.g. when two
        // source paths are mapped onto the same target path.
        var owner = new Dictionary<Guid, string>();
        var clashes = new List<string>();
        foreach (var row in oldRows)
        {
            if (!Guid.TryParse(row.Id, out var id))
            {
                continue;
            }

            var final = changes.TryGetValue(id, out var n) ? n : id;
            if (owner.TryGetValue(final, out var other))
            {
                clashes.Add($"\"{other}\" and \"{row.Path}\"");
                continue;
            }

            owner[final] = row.Path;
        }

        if (clashes.Count > 0)
        {
            throw new InvalidOperationException(
                $"{clashes.Count} item(s) would get the same ID as another item (e.g. {string.Join("; ", clashes.Take(3))}); "
                + "check for mappings that merge two source paths into one.");
        }

        var maps = new ItemIdMaps();
        foreach (var (oldId, newId) in changes)
        {
            maps.Add(oldId, newId);
        }

        return maps;
    }
}
