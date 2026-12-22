namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>
/// Path helpers that treat both \ and / as separators on every host OS, so
/// Windows paths from a backup match when the server runs on Linux and back.
/// </summary>
internal static class PathUtil
{
    /// <summary>
    /// Converts <paramref name="p"/> to forward slashes and removes ".", ".." and
    /// repeated separators. A leading "//" (UNC share) is kept.
    /// </summary>
    public static string NormPath(string p)
    {
        p = p.Replace('\\', '/');
        if (p.StartsWith("//", StringComparison.Ordinal))
        {
            return "/" + Clean(p[1..]);
        }

        return Clean(p);
    }

    /// <summary>Reports whether p is a Windows drive (C:\...) or UNC (\\host\...) path.</summary>
    public static bool IsWindowsPath(string p)
    {
        if (p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]))
        {
            return true;
        }

        return p.StartsWith(@"\\", StringComparison.Ordinal);
    }

    /// <summary>Reports whether p is an absolute path on any OS.</summary>
    public static bool LooksAbsolute(string p)
        => p.StartsWith('/') || p.StartsWith('\\') || IsWindowsPath(p);

    /// <summary>
    /// Reports whether <paramref name="p"/> equals <paramref name="baseDir"/> or lies
    /// beneath it, and returns the remainder ("." when equal). Both must be
    /// <see cref="NormPath"/>'d. Windows paths compare case-insensitively.
    /// </summary>
    public static bool CutPathPrefix(string p, string baseDir, out string rel)
    {
        rel = string.Empty;
        var cmp = IsWindowsPath(baseDir) || baseDir.StartsWith("//", StringComparison.Ordinal)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(p, baseDir, cmp))
        {
            rel = ".";
            return true;
        }

        if (baseDir.EndsWith('/'))
        {
            // A root such as "/".
            if (p.Length > baseDir.Length && p.StartsWith(baseDir, cmp))
            {
                rel = p[baseDir.Length..];
                return true;
            }

            return false;
        }

        if (p.Length > baseDir.Length && p[baseDir.Length] == '/' && p.StartsWith(baseDir, cmp))
        {
            rel = p[(baseDir.Length + 1)..];
            return true;
        }

        return false;
    }

    /// <summary>
    /// Reports whether s is non-empty and only holds lower-case hex digits and
    /// dashes, the character set of every Jellyfin ID format.
    /// </summary>
    public static bool IsHexLike(string s)
    {
        if (s.Length == 0)
        {
            return false;
        }

        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f') && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    // Go's path.Clean: lexical processing of "." and ".." on a "/"-separated path.
    private static string Clean(string p)
    {
        if (p.Length == 0)
        {
            return ".";
        }

        var rooted = p[0] == '/';
        var parts = new List<string>();
        foreach (var part in p.Split('/'))
        {
            switch (part)
            {
                case "":
                case ".":
                    break;
                case "..":
                    if (parts.Count > 0 && parts[^1] != "..")
                    {
                        parts.RemoveAt(parts.Count - 1);
                    }
                    else if (!rooted)
                    {
                        parts.Add(part);
                    }

                    break;
                default:
                    parts.Add(part);
                    break;
            }
        }

        var joined = string.Join('/', parts);
        if (rooted)
        {
            return "/" + joined;
        }

        return joined.Length == 0 ? "." : joined;
    }
}
