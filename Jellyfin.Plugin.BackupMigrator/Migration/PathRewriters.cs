namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>One from → to path prefix mapping.</summary>
/// <param name="From">The old path prefix.</param>
/// <param name="To">The new path prefix.</param>
public sealed record PathMapping(string From, string To);

/// <summary>
/// Replaces the prefix of path strings according to the mappings; the longest
/// matching source wins.
/// </summary>
internal sealed class RootPathRewriter : IStringRewriter
{
    private readonly (string From, string To)[] _pairs;
    private readonly string _separator;
    private readonly Action<string>? _onUnmatchedPath;

    /// <param name="mappings">User mappings; sources must be absolute or %Placeholder%.</param>
    /// <param name="separator">The target installation's separator, "/" or "\".</param>
    /// <param name="onUnmatchedPath">Called for absolute paths no mapping covers.</param>
    public RootPathRewriter(IEnumerable<PathMapping> mappings, string separator, Action<string>? onUnmatchedPath = null)
    {
        // Virtual paths are resolved by Jellyfin at runtime and must stay as they are.
        var all = mappings
            .Select(m => (From: PathUtil.NormPath(m.From), To: m.To.Replace('\\', '/')))
            .OrderByDescending(p => p.From.Length)
            .Append(("%MetadataPath%", "%MetadataPath%"))
            .Append(("%AppDataPath%", "%AppDataPath%"));
        _pairs = all.ToArray();
        _separator = separator;
        _onUnmatchedPath = onUnmatchedPath;
    }

    public bool TryRewrite(string value, out string result)
    {
        if (JsonText.TryRewriteEmbedded(value, this, out result, out var modified))
        {
            return modified > 0;
        }

        result = value;
        var p = PathUtil.NormPath(value);
        foreach (var (from, to) in _pairs)
        {
            if (!PathUtil.CutPathPrefix(p, from, out var rel))
            {
                continue;
            }

            var newPath = rel == "." ? to : to.TrimEnd('/') + "/" + rel;
            var rewritten = newPath.Replace("/", _separator, StringComparison.Ordinal);
            if (rewritten == value)
            {
                return false; // mapped onto itself, e.g. %AppDataPath%
            }

            result = rewritten;
            return true;
        }

        // Only report values that are clearly paths; titles, dates, base64
        // blobs and lone separators ("/", "%") such as option values are not.
        if (value.Length > 1 && (PathUtil.LooksAbsolute(value) || value.StartsWith('%')))
        {
            _onUnmatchedPath?.Invoke(value);
        }

        return false;
    }
}

/// <summary>
/// Replaces old item IDs that appear as a path component (a file stem or a
/// folder name) with the new ID, including the two-character prefix folder that
/// Jellyfin puts in front of metadata folders ("83/833addde...").
/// </summary>
internal sealed class IdPathRewriter : IStringRewriter
{
    private readonly IReadOnlyDictionary<string, string> _idMap;
    private readonly string _separator;

    public IdPathRewriter(IReadOnlyDictionary<string, string> idMap, string separator)
    {
        _idMap = idMap;
        _separator = separator;
    }

    public bool TryRewrite(string value, out string result)
    {
        // IDs inside the "Data" column, e.g. CollectionFolder.PhysicalFolderIds.
        if (JsonText.TryRewriteEmbedded(value, this, out result, out var modified))
        {
            return modified > 0;
        }

        return TryReplaceIdInPath(value, out result);
    }

    public bool TryReplaceIdInPath(string p, out string result)
    {
        result = p;
        if (p.Length == 0 || _idMap.Count == 0)
        {
            return false;
        }

        var clean = PathUtil.NormPath(p);
        var isAbs = clean.StartsWith('/');
        var parts = (isAbs ? clean[1..] : clean).Split('/');

        // The file name stem, for files named after the ID.
        var last = parts[^1];
        var ext = Path.GetExtension(last);
        var stem = last[..^ext.Length];
        if (PathUtil.IsHexLike(stem) && _idMap.TryGetValue(stem, out var newStem))
        {
            parts[^1] = newStem + ext;
            result = Assemble(parts, isAbs);
            return true;
        }

        // Folder names.
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var part = parts[i];
            if (!PathUtil.IsHexLike(part) || !_idMap.TryGetValue(part, out var newId))
            {
                continue;
            }

            parts[i] = newId;
            if (i > 0)
            {
                var parent = parts[i - 1];
                if (PathUtil.IsHexLike(parent) && part.StartsWith(parent, StringComparison.Ordinal))
                {
                    parts[i - 1] = newId[..parent.Length];
                }
            }

            result = Assemble(parts, isAbs);
            return true;
        }

        return false;
    }

    private string Assemble(string[] parts, bool isAbs)
    {
        var joined = string.Join('/', parts);
        if (isAbs)
        {
            joined = "/" + joined;
        }

        return joined.Replace("/", _separator, StringComparison.Ordinal);
    }
}
