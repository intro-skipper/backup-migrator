namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>One from → to path prefix mapping.</summary>
/// <param name="From">The old path prefix.</param>
/// <param name="To">The new path prefix.</param>
public sealed record PathMapping(string From, string To);

/// <summary>The folders behind Jellyfin's path placeholders on the server that was backed up.</summary>
/// <param name="ProgramData">The data directory (ProgramDataPath), or "" when unknown.</param>
/// <param name="Metadata">The configured metadata folder, or "" for the default one.</param>
internal sealed record SourceFolders(string ProgramData, string Metadata);

/// <summary>
/// Replaces the prefix of path strings according to the mappings; the longest
/// matching source wins.
/// </summary>
/// <remarks>
/// Jellyfin stores paths below its data and metadata folders with a placeholder
/// and resolves it at runtime, so those values stay as they are. The exception is
/// a mapping for a folder inside them, such as a library in the data directory.
/// </remarks>
internal sealed class RootPathRewriter : IStringRewriter
{
    private readonly (string From, string To)[] _pairs;
    private readonly VirtualFolder[] _virtualFolders;
    private readonly string _separator;
    private readonly bool _sourceIsWindows;
    private readonly Action<string>? _onUnmatchedPath;

    /// <param name="mappings">User mappings; sources must be absolute or %Placeholder%.</param>
    /// <param name="separator">The target installation's separator, "/" or "\".</param>
    /// <param name="onUnmatchedPath">Called for absolute paths no mapping covers.</param>
    /// <param name="source">The folders behind the placeholders; without them placeholder paths are kept.</param>
    public RootPathRewriter(
        IEnumerable<PathMapping> mappings,
        string separator,
        Action<string>? onUnmatchedPath = null,
        SourceFolders? source = null)
    {
        _pairs = mappings
            .Select(m => (From: PathUtil.NormPath(m.From), To: separator == "/" ? m.To : m.To.Replace('\\', '/')))
            .OrderByDescending(p => p.From.Length)
            .ToArray();
        _separator = separator;
        _onUnmatchedPath = onUnmatchedPath;
        _sourceIsWindows = source is not null && PathUtil.IsWindowsPath(source.ProgramData);

        var oldRoot = source is null or { ProgramData: "" } ? string.Empty : PathUtil.NormPath(source.ProgramData);
        var newRoot = Map(oldRoot);
        var oldMetadata = source?.Metadata ?? string.Empty;
        var metadata = oldMetadata.Length == 0
            ? new VirtualFolder("%MetadataPath%", Below(oldRoot, "/metadata"), Below(newRoot, "/metadata"))
            : new VirtualFolder("%MetadataPath%", WithEnding(PathUtil.NormPath(oldMetadata)), WithEnding(Map(PathUtil.NormPath(oldMetadata))));

        // The order in which Jellyfin replaces them.
        _virtualFolders = [new("%AppDataPath%", Below(oldRoot, "/data"), Below(newRoot, "/data")), metadata];

        static string Below(string root, string rest) => root.Length == 0 ? root : root.TrimEnd('/') + rest;

        // A setting with a trailing separator is stored as "%MetadataPath%People/...".
        string WithEnding(string path) => oldMetadata[^1] is '/' or '\\' ? path.TrimEnd('/') + "/" : path;
    }

    public bool TryRewrite(string value, out string result)
    {
        if (JsonText.TryRewriteEmbedded(value, this, out result, out var modified))
        {
            return modified > 0;
        }

        result = value;
        var p = PathUtil.NormPath(value, _sourceIsWindows);
        if (TryMap(p, out var newPath, out _) || TryRewriteVirtual(p, out newPath))
        {
            if (p.Length > 1 && value[^1] is '/' or '\\' && !newPath.EndsWith('/'))
            {
                // Paths Jellyfin stores relative to a folder such as MetadataPath
                // were cut right after this separator.
                newPath += "/";
            }

            result = newPath.Replace("/", _separator, StringComparison.Ordinal);
            return result != value; // equal when mapped onto itself
        }

        // Only report values that are clearly paths; titles, dates, base64
        // blobs and lone separators ("/", "%") such as option values are not.
        // The log folder placeholder in logging.json is resolved at startup.
        if (value.Length > 1
            && (PathUtil.LooksAbsolute(value) || value.StartsWith('%'))
            && !value.StartsWith("%JELLYFIN_LOG_DIR%", StringComparison.Ordinal))
        {
            _onUnmatchedPath?.Invoke(value);
        }

        return false;
    }

    private bool TryMap(string p, out string newPath, out string matchedFrom)
    {
        foreach (var (from, to) in _pairs)
        {
            if (PathUtil.CutPathPrefix(p, from, out var rel))
            {
                newPath = rel == "." ? to : to.TrimEnd('/') + "/" + rel;
                matchedFrom = from;
                return true;
            }
        }

        newPath = p;
        matchedFrom = string.Empty;
        return false;
    }

    private string Map(string p)
    {
        TryMap(p, out var newPath, out _);
        return newPath;
    }

    private bool TryRewriteVirtual(string p, out string newPath)
    {
        newPath = p;
        var folder = Array.Find(_virtualFolders, f => p.StartsWith(f.Placeholder, StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            return false;
        }

        // Jellyfin replaces plain text, so a sibling of the data folder can be
        // stored with the placeholder too ("%AppDataPath%2").
        var full = folder.Old + p[folder.Placeholder.Length..];
        if (folder.Old.Length == 0 || !TryMap(full, out var mapped, out var from))
        {
            return true;
        }

        // A mapping of the folder itself or a parent moves the placeholder with it.
        var root = PathUtil.NormPath(folder.Old);
        if (PathUtil.CutPathPrefix(full, root, out _)
            && !(PathUtil.CutPathPrefix(from, root, out var below) && below != "."))
        {
            return true;
        }

        var target = Array.Find(_virtualFolders, f => f.New.Length > 0 && mapped.StartsWith(f.New, StringComparison.OrdinalIgnoreCase));
        newPath = target is null ? mapped : target.Placeholder + mapped[target.New.Length..];
        return true;
    }

    private sealed record VirtualFolder(string Placeholder, string Old, string New);
}

/// <summary>
/// Replaces old item IDs that appear as a path component (a file stem or a
/// folder name) with the new ID, including the two-character prefix folder that
/// Jellyfin puts in front of metadata folders ("83/833addde...").
/// </summary>
internal sealed class IdPathRewriter : IStringRewriter
{
    private const int DashedLength = 36;
    private const int PlainLength = 32;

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

        return TryReplaceIdInPath(value, out result)
            || TryReplaceIdPrefix(value, out result)
            || TryReplaceIdList(value, out result);
    }

    // User preferences such as OrderedViews hold several IDs, separated by commas.
    private bool TryReplaceIdList(string value, out string result)
    {
        result = value;
        if (!value.Contains(',', StringComparison.Ordinal))
        {
            return false;
        }

        var ids = value.Split(',');
        if (!ids.All(id => Guid.TryParse(id, out _)))
        {
            return false;
        }

        result = string.Join(',', ids.Select(id => _idMap.GetValueOrDefault(id, id)));
        return result != value;
    }

    // Keys built from a series ID: UserData.CustomDataKey ("<dashed ID>001005" for
    // S01E05, "<dashed ID>001" for a season) and a season's PresentationUniqueKey
    // ("<plain ID>-001").
    private bool TryReplaceIdPrefix(string value, out string result)
    {
        result = value;
        var length = value.Length > 8 && value[8] == '-' ? DashedLength : PlainLength;
        if (value.Length < length + 3 || !_idMap.TryGetValue(value[..length], out var newId))
        {
            return false;
        }

        var suffix = value[length..];
        var digits = suffix;
        if (length == PlainLength)
        {
            if (suffix[0] != '-')
            {
                return false;
            }

            digits = suffix[1..];
        }

        if (digits.Length < 3 || !digits.All(char.IsAsciiDigit))
        {
            return false;
        }

        result = newId + suffix;
        return true;
    }

    public bool TryReplaceIdInPath(string p, out string result)
    {
        result = p;
        if (p.Length == 0 || _idMap.Count == 0)
        {
            return false;
        }

        // Paths were already rewritten for the target.
        var clean = PathUtil.NormPath(p, windows: _separator == "\\");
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
