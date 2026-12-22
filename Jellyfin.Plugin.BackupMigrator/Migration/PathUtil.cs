namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>
/// Path helpers that understand Windows and Unix paths on every host OS, so
/// Windows paths from a backup match when the server runs on Linux and back.
/// </summary>
internal static class PathUtil
{
    /// <summary>
    /// Converts <paramref name="p"/> to forward slashes and removes ".", ".." and
    /// repeated separators. A leading "//" (UNC share) is kept. A backslash is only
    /// a separator in Windows paths; on Linux it may be part of a file name.
    /// </summary>
    /// <param name="p">The path.</param>
    /// <param name="windows">Whether p is known to come from Windows; otherwise its start tells.</param>
    public static string NormPath(string p, bool windows = false)
    {
        if (windows || p.StartsWith('\\') || IsWindowsPath(p))
        {
            p = p.Replace('\\', '/');
        }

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
    /// Reports whether p is an absolute path on a target that uses
    /// <paramref name="separator"/>.
    /// </summary>
    public static bool IsAbsoluteFor(string p, string separator)
        => separator == "/"
            ? p.StartsWith('/')
            : p.StartsWith("//", StringComparison.Ordinal)
                || (IsWindowsPath(p) && (p[0] == '\\' || p.Length == 2 || p[2] is '/' or '\\'));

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
    /// Returns the folders that are not equal to or beneath one of
    /// <paramref name="covered"/> or an earlier returned folder.
    /// </summary>
    public static List<string> Uncovered(IEnumerable<string?> folders, IEnumerable<string> covered)
    {
        var bases = covered.Select(c => NormPath(c)).ToList();
        var result = new List<string>();
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder) || bases.Any(b => CutPathPrefix(NormPath(folder), b, out _)))
            {
                continue;
            }

            bases.Add(NormPath(folder));
            result.Add(folder);
        }

        return result;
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
