using System.IO.Compression;

namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>The space on the disk that holds a folder.</summary>
/// <param name="Disk">Equal for two folders on the same disk, but two disks can share it.</param>
/// <param name="Free">The bytes available to the server.</param>
internal sealed record DiskInfo(string Disk, long Free);

/// <summary>
/// Checks for enough disk space before a backup is unpacked. The disk usually
/// also holds the live database, which must not run out of space.
/// </summary>
internal static class DiskSpace
{
    /// <summary>What stays free for the running server.</summary>
    public const long Reserve = 512L * 1024 * 1024;

    // An unpacked file fills whole disk blocks and needs a directory entry, which
    // adds up for hundreds of thousands of small files.
    private const long PerFile = 4096;

    // How much the free space of one disk may change between two readings.
    private const long Drift = 64L * 1024 * 1024;

    /// <summary>Returns a message when a disk is too full to migrate the backup, or null.</summary>
    /// <param name="backupZip">The backup to migrate.</param>
    /// <param name="workParent">The existing folder that will hold the unpacked backup.</param>
    /// <param name="outputDir">The folder that will hold the migrated backup.</param>
    /// <param name="added">The bytes that are added to the backup.</param>
    /// <param name="getDisk">Returns the disk of a folder, or null when that is unknown.</param>
    public static string? Check(string backupZip, string workParent, string outputDir, long added, Func<string, DiskInfo?> getDisk)
    {
        long content;
        long unpacked;
        long largest;
        using (var zip = ZipFile.OpenRead(backupZip))
        {
            content = zip.Entries.Sum(e => e.Length);
            unpacked = content + (zip.Entries.Count * PerFile);

            // A database table is replaced by a new file, before the backup is packed.
            largest = zip.Entries.Where(e => e.FullName.StartsWith("Database", StringComparison.Ordinal)).Select(e => e.Length).DefaultIfEmpty().Max();
        }

        // The migrated backup is compressed less, but never grows past its content.
        var packed = Math.Min(content, new FileInfo(backupZip).Length * 3 / 2) + added;
        unpacked += added;

        var work = getDisk(workParent);
        var output = getDisk(outputDir);
        if (work is not null && output is not null && work.Disk == output.Disk && Math.Abs(work.Free - output.Free) < Drift)
        {
            return Compare(workParent, work.Free, unpacked + Math.Max(largest, packed));
        }

        return (work is null ? null : Compare(workParent, work.Free, unpacked + largest))
            ?? (output is null ? null : Compare(outputDir, output.Free, packed));

        static string? Compare(string folder, long free, long needed)
            => free >= needed + Reserve
                ? null
                : $"Not enough disk space at {folder}: the migration needs about {Format(needed + Reserve)}, but only {Format(free)} is free.";

        static string Format(long bytes) => FormattableString.Invariant($"{bytes / (1024.0 * 1024 * 1024):0.0} GB");
    }

    /// <summary>Looks up the disk of a folder; null when the system cannot tell, such as for a network share.</summary>
    public static DiskInfo? GetDisk(string folder)
    {
        try
        {
            var drive = new DriveInfo(folder);

            // On Linux the name is just the folder. Two mounts of one disk have the
            // same size and format, but so can two disks; Check compares the free
            // space as well.
            var disk = OperatingSystem.IsWindows() ? drive.Name : $"{drive.DriveFormat}:{drive.TotalSize}";
            return new DiskInfo(disk, drive.AvailableFreeSpace);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
