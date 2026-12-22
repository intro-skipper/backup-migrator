# Backup Migrator (Jellyfin plugin)

Moves a running Jellyfin server to new media or data paths. The plugin creates a
full system backup, rewrites it for the new paths and leaves you a migrated
backup to restore — on another machine, or into this server.

## What it changes

- Every stored path (database export, `config/**/*.xml`, library `options.xml`
  and `.mblink` files, NFO metadata, collection and playlist XML), including
  paths inside JSON held in database columns.
- Item IDs that Jellyfin derives from paths. They are recomputed exactly like
  `LibraryManager.GetNewItemIdInternal`; IDs derived from anything else are left
  alone, and the run stops if two items would end up with one ID.
- Metadata files and folders named after a changed ID. Renames go through a
  temporary name first, so swapping two libraries' paths is safe.
- Optionally drops `config/encoding.xml` (machine-specific transcoding settings)
  and `config/network.xml` (port, bind addresses, HTTPS certificate, proxies).
  Jellyfin recreates both with defaults.

`%AppDataPath%` and `%MetadataPath%` paths are resolved by Jellyfin itself and
stay as they are.

## Using it

1. Install the plugin and open **Dashboard → Plugins → Backup Migrator**.
2. The table lists the data directory and every library folder, each mapped onto
   itself. Change the new path of whatever moves and pick the target's path style.
3. **Create backup and migrate**. The original backup and
   `jellyfin-backup-<date>-migrated.zip` both end up in the backup folder (and in
   Dashboard → Backups).
4. Then either
   - **Download migrated backup**, start the new Jellyfin once (a restore into a
     server that never started fails: its database has no tables yet), stop it
     and run it with `--restore-archive /path/to/…-migrated.zip`, or
   - **Restore into this server**: Jellyfin restores the migrated backup and
     restarts. Only use this with paths that exist on this machine.

## Building

```
dotnet build -c Release
dotnet test
```

Only `Jellyfin.Plugin.BackupMigrator.dll` is shipped; Jellyfin provides the rest.
`build.yaml` is the manifest for packaging with jprm. The plugin targets
Jellyfin 12.4 (`net10.0`); other major versions need their own build.

## API

All endpoints need an administrator.

| Method | Path | |
|---|---|---|
| GET | `/BackupMigrator/Suggestions` | Data directory, library folders, last mappings |
| POST | `/BackupMigrator/Start` | Start backup + migration |
| GET | `/BackupMigrator/Status?since=n` | State and log lines from index `n` |
| GET | `/BackupMigrator/Download` | The migrated backup |
| POST | `/BackupMigrator/Restore` | Restore the migrated backup here and restart |
