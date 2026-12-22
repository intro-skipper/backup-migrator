namespace Jellyfin.Plugin.BackupMigrator.Migration;

/// <summary>Receives progress messages from a migration.</summary>
public interface IMigrationLog
{
    void Info(string message);

    void Warn(string message);
}

/// <summary>A log that discards everything; for tests and callers that need no output.</summary>
public sealed class NullMigrationLog : IMigrationLog
{
    public static readonly NullMigrationLog Instance = new();

    public void Info(string message)
    {
    }

    public void Warn(string message)
    {
    }
}
