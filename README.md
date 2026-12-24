# Backup Migrator (Jellyfin plugin)

Moves a running Jellyfin server to new media or data paths. The plugin creates a
full system backup, rewrites it for the new paths and leaves you a migrated
backup to restore — on another machine, or into this server.

**This is a proof of concept.** It shows that such a move can work; ideally it
[would be part of Jellyfin](#this-should-be-part-of-jellyfin).

This project is not affiliated with, endorsed by, or officially connected to the
Jellyfin project.

> [!WARNING]
> **Use this plugin at your own risk.** It rewrites your server's database and
> settings, and restoring a migrated backup replaces the ones in use. Keep the
> original, unmigrated backup, and a copy of it outside this server, until you
> have checked that everything works after the move.
>
> **Use the same Jellyfin version on both servers.** Update before or after the
> move, not during it.
>
> **If you do not understand the settings, do not use this plugin.** Wrong paths
> give you a backup that does not work.

## Why it is needed

Jellyfin can back up and restore a server, but only to the same paths. Its backup
holds the full path of every media file, and a restore puts them back unchanged. If
the files are somewhere else on the new server, for example `/media/movies` instead
of `D:\Movies`, Jellyfin cannot find them.

Changing the library folders by hand does not solve this. Jellyfin calculates the ID
of a film or episode from its path, so a new path means a new ID. The next scan then
removes the old items and adds the same files as new ones. What was stored under the
old ID no longer fits:

- **Watched marks, progress and favourites** come back only for items that Jellyfin
  recognises by something else, such as a TMDb or IMDb number.
- **Playlists and collections** can lose their entries, because Jellyfin deletes the
  links together with the old items.
- **Images, trickplay images and Intro Skipper data** are stored per ID, unless they
  are saved next to the media files. They have to be downloaded or created again,
  which can take days for a large library.
- **The date added** can change, so old films may show up as new.

Replacing the paths in the database is not enough either, because the IDs would no
longer match them. This plugin changes both together, so the new server sees the same
library as before.

## What it changes

- Every stored path (database export, XML and JSON files in `config`, library `options.xml`
  and `.mblink` files, NFO metadata, collection and playlist XML), including
  paths inside JSON held in database columns.
- Item IDs that Jellyfin derives from paths. They are recomputed exactly like
  `LibraryManager.GetNewItemIdInternal`; IDs derived from anything else are left
  alone, and the run stops if two items would end up with one ID.
  This includes people, studios, genres and artists when a custom metadata folder
  outside the data directory moves.
- Keys that contain such an ID, such as the watch data keys of episodes.
- **Intro Skipper data**, if that plugin is used here: its segments, disabled
  items, season settings and analysis cache (`data/introskipper`) are added to the
  migrated backup with their item IDs updated, so nothing has to be analysed
  again. Jellyfin's own backup does not contain them. This needs both
  `introskipper-v2.db` and `introskipper-cache.db`; if one is missing, the option
  is not shown and neither is added.
- Metadata files and folders named after a changed ID. Renames go through a
  temporary name first, so swapping two libraries' paths is safe.
- Optionally resets `config/encoding.xml` (machine-specific transcoding settings)
  and `config/network.xml` (port, bind addresses, HTTPS certificate, proxies).
  Restoring then replaces the target's own settings with Jellyfin's defaults.

`%AppDataPath%` and `%MetadataPath%` paths are resolved by Jellyfin itself and
stay as they are, unless a folder inside them (such as a library in the data
directory) has a mapping of its own.

## What it does not change

- **Not in Jellyfin's backup**, so copy or set up again yourself: plugins and
  their settings (`plugins/`), Live TV timers (`data/livetv/*.json`) and an
  uploaded splash screen (`data/splashscreen-upload.*`). Extracted attachments
  are missing too, but Jellyfin recreates them.
- **Intro Skipper itself and its settings** are not in the backup. On a new server,
  restore first, then install Intro Skipper (the same or a newer version) and copy
  `plugins/configurations/IntroSkipper.xml` while the server is stopped. With other
  settings, or if the media files lose their modification date when you copy them,
  it analyses episodes again.
- **Custom metadata folder:** Jellyfin restores metadata files into the metadata
  folder in use *before* the restore. If the migrated backup configures another
  one, move the files there afterwards; the log names the folder.
- **Local M3U tuner files:** Live TV channel IDs contain a hash of the file's
  path. If the file moves, Jellyfin will probably create the channels again
  without their favourites.

## Installing

Only the server you move away from needs the plugin. It is one file that you copy by
hand:

1. Download `Jellyfin.Plugin.BackupMigrator.dll` from the
   [latest release](https://github.com/intro-skipper/backup-migrator/releases/latest).
2. Create the folder `plugins/BackupMigrator` inside Jellyfin's data directory
   (`JELLYFIN_DATA_DIR` in the table below) and copy the file into it. The user that
   Jellyfin runs as needs write access to the folder.
3. Restart Jellyfin.

With Docker, for a container named `jellyfin`, run this in the folder with the DLL.
Official image:

```
docker exec jellyfin mkdir -p /config/plugins/BackupMigrator
docker cp Jellyfin.Plugin.BackupMigrator.dll jellyfin:/config/plugins/BackupMigrator/
docker restart jellyfin
```

linuxserver.io image:

```
docker exec jellyfin mkdir -p /config/data/plugins/BackupMigrator
docker cp Jellyfin.Plugin.BackupMigrator.dll jellyfin:/config/data/plugins/BackupMigrator/
docker exec jellyfin chown -R abc:abc /config/data/plugins
docker restart jellyfin
```

## Using it

Want an AI assistant to guide you? Give it the file [AI-GUIDE.md](AI-GUIDE.md) with
this prompt:

```text
Follow the attached guide and help me move my Jellyfin server with the
Backup Migrator plugin.

Go one step at a time and wait for my answer before the next step.
Ask me if you need to know something. Do not guess paths or versions.
Start with the questions from step 1.
```

An assistant that supports MCP can also [connect to the plugin](#ai-assistants-mcp).

Assistants make mistakes, so check every path yourself. Remove passwords and keys
before you paste a compose file or a log.

1. [Install the plugin](#installing) on the old server and open
   **Dashboard → Plugins → Backup Migrator**.
2. The table lists the server's data, config, cache and log directories, every
   library folder, and metadata and recording folders kept elsewhere. Change the
   new path of whatever moves and pick the target's path style. A folder inside
   another one follows it until you edit it. New paths must be absolute and in the
   target's path style.

   The server directories differ between installs. The plugin detects the ones in
   use here and shows which install type they look like (a guess). **Target install** fills in the target's defaults, which you can
   still edit:

   | | Official Docker image | linuxserver.io image | Debian/Ubuntu package | Windows installer |
   |---|---|---|---|---|
   | `JELLYFIN_DATA_DIR` | `/config` | `/config/data` | `/var/lib/jellyfin` | `C:\ProgramData\Jellyfin\Server` |
   | `JELLYFIN_CONFIG_DIR` | `/config/config` | `/config` | `/etc/jellyfin` | `C:\ProgramData\Jellyfin\Server\config` |
   | `JELLYFIN_CACHE_DIR` | `/cache` | `/config/cache` | `/var/cache/jellyfin` | `C:\ProgramData\Jellyfin\Server\cache` |
   | `JELLYFIN_LOG_DIR` | `/config/log` | `/config/log` | `/var/log/jellyfin` | `C:\ProgramData\Jellyfin\Server\log` |
3. **Create backup and migrate**. The disk needs room for the unpacked backup and a
   second zip; this is checked before unpacking. The original backup ends up in the
   backup folder and in Dashboard → Backups. The migrated one,
   `jellyfin-backup-<date>-migrated.zip`, goes into the folder `migrated` in there.
   The Dashboard does not list it, so that nobody restores it into the old server
   by mistake.
4. Then either
   - **Download migrated backup** and restore it on the new server.

     *Official Docker image:* start the new Jellyfin once (a restore into a server
     that never started fails: its database has no tables yet), stop it and run it
     with `--restore-archive /path/to/…-migrated.zip`. Remove the option afterwards.

     *Every other install:* finish the setup wizard, copy the file into the folder
     `data/backups` inside Jellyfin's data directory and restore it under
     Dashboard → Backups. A new server does not have that folder yet, so create it.
     The user that Jellyfin runs as must be able to read the file. Do not start
     Jellyfin by hand with `--restore-archive` there: without the service's own
     settings it uses another data directory and restores into that one.

     For the linuxserver.io image (`jellyfin` is the container's name here):

     ```
     docker exec jellyfin mkdir -p /config/data/data/backups
     docker cp …-migrated.zip jellyfin:/config/data/data/backups/
     docker exec jellyfin chown -R abc:abc /config/data/data/backups
     ```

     Or
   - **Restore into this server**: move the media files first, with Jellyfin stopped.
     Then Jellyfin restores the migrated backup and restarts. This is refused when the backup was made for another server: when its
     data or config directory or its path style differs from this one's, or a new
     path does not exist here.

     If you use Intro Skipper, stop the server and copy its `introskipper` folder
     (in the `data` folder inside Jellyfin's data directory) before you do this. The
     original backup does not contain it: to undo the move, restore the original
     backup, stop the server, and replace the folder with your copy. Otherwise its
     data keeps the new item IDs, and Intro Skipper deletes it when it cleans up.

     In the linuxserver.io image the folder must belong to the user `abc` again.
     Otherwise Intro Skipper cannot write to its databases ("attempt to write a
     readonly database"). Remove the old folder first: a leftover `-wal` file in it
     would damage the databases you copy back. With your copy in the current folder
     and a container named `jellyfin`:

     ```
     docker stop jellyfin
     docker run --rm --volumes-from jellyfin --entrypoint rm lscr.io/linuxserver/jellyfin -r /config/data/data/introskipper
     docker cp introskipper jellyfin:/config/data/data/
     docker start jellyfin
     docker exec jellyfin chown -R abc:abc /config/data/data/introskipper
     docker restart jellyfin
     ```

     To undo a move, also move the media files back, with Jellyfin stopped, before
     you restore the original backup. This brings back the state of that backup:
     everything that changed on the server since then is lost, such as what was
     watched after the move.

## AI assistants (MCP)

The plugin has an [MCP](https://modelcontextprotocol.io) endpoint, so an AI assistant can
read the paths and the log itself instead of asking you for them. It is off until you
create a key under **AI assistant (MCP)** on the plugin's page. The page then shows the
settings for your assistant. In Claude Code, for example:

```
claude mcp add --transport http jellyfin-backup-migrator http://<server>:8096/BackupMigrator/Mcp --header "Authorization: Bearer <key>"
```

| Tool | Needs | |
|---|---|---|
| `read_guide` | any key | [AI-GUIDE.md](AI-GUIDE.md) |
| `get_server_folders` | any key | Server directories, library folders, last mappings |
| `get_status` | any key | State and log |
| `check_restore` | any key | Why the backup cannot be restored here, if so |
| `start_migration` | "may start" | Start backup + migration |
| `cancel_migration` | "may start" | Stop it |

How it is protected:

- **Its own key**, not a Jellyfin API key, which would control the whole server. The key
  works only here and for 7 days. The server stores only its hash. A new key replaces
  the old one, and you can delete it at any time.
- **Read-only by default.** Starting and cancelling have to be allowed for each key, and
  an assistant can start at most three migrations per hour and ten with one key, because
  each one writes a full backup. It cannot use a network share as a new path; enter those on the page.
- **No restore and no download.** A restore replaces the server's database, and a backup
  contains password hashes and access tokens. Only you can do these, on the page. It lists
  the paths of the backup, and restores only the backup it shows, not a newer one.
- **Local network only**, as set under Dashboard → Networking. Requests from browsers are
  refused, and so are those through a reverse proxy that is not one of Jellyfin's known
  proxies. For access from elsewhere, use a VPN or an SSH tunnel. A proxy that does not
  send `X-Forwarded-For`, and Docker setups that hide the client's address, make every
  client look local; only the key protects the endpoint then.
- **Every tool call is logged** in Jellyfin's log.

**Over Tailscale**, or another VPN whose addresses Jellyfin does not count as local, the
endpoint answers 403 until you allow your computer:

1. Find its VPN address, for Tailscale with `tailscale ip -4`. Jellyfin's log also shows it,
   after `MCP: refused a request from outside the local network`.
2. Add it under Dashboard → Networking → LAN networks, for example `100.101.102.103/32`.
   If the field was empty, also add the networks that were local by default, because your
   entries replace them: `127.0.0.0/8, 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16`, and any
   IPv6 networks you use.
3. Save, and restart Jellyfin if the endpoint still answers 403.

Jellyfin then treats that computer as local everywhere, for example for bitrate limits.

**If Claude Code says to check the token** after an HTTP 403, the key is not the problem: a
missing, wrong or expired key gets 401. The reason for the 403 is in the plugin's response,
which Claude Code writes to its debug log (`claude --debug-file <file>`).

What the assistant reads goes to its provider: folder names, library names and the log.
Without HTTPS, others in your network could read the key. Assistants that run in the
provider's cloud cannot connect, because they are not in your network.

## This should be part of Jellyfin

Moving a server to new paths is a common need, and it should not take a plugin.
Ideally Jellyfin would do this itself: its own restore would ask for the new paths
and update the item IDs. The best place might even be the setup wizard, where a new
server could offer "Restore from a backup" and ask where each library is now. This
plugin is a proof of concept for that.

## Building

```
dotnet build -c Release
dotnet test
```

Only `Jellyfin.Plugin.BackupMigrator.dll` is shipped; Jellyfin provides the rest.
`build.yaml` is the manifest for packaging with jprm. The plugin targets
Jellyfin 12.4 (`net10.0`); other major versions need their own build.

[TESTING.md](TESTING.md) lists the tests on a real Jellyfin server, and what has not
been tested.

## API

All endpoints need an administrator, except `Mcp`, which has [a key of its own](#ai-assistants-mcp). A request that is refused returns its reason
as a JSON string: 400 for invalid input, 409 when it does not fit the current
state (already running, library scan in progress, nothing to cancel or restore).
A body that does not match the expected fields gets ASP.NET's own 400 or 415
response, a JSON object.

| Method | Path | |
|---|---|---|
| GET | `/BackupMigrator/Suggestions` | Server directories, guessed install type, library and other folders, last mappings |
| POST | `/BackupMigrator/Start` | Start backup + migration |
| POST | `/BackupMigrator/Cancel` | Stop the running migration; a backup Jellyfin is creating finishes first |
| GET | `/BackupMigrator/Status?since=n&runId=id` | State and log lines from index `n`. Pass the last `NextIndex` and `RunId`; when another run has started, the whole log is returned |
| GET | `/BackupMigrator/Download?id=id` | The migrated backup. With `id`, the `OutputId` from the status, only that one |
| GET | `/BackupMigrator/RestoreCheck` | Why the migrated backup cannot be restored here (`Problem`), if so; slow for unreachable network shares |
| POST | `/BackupMigrator/Restore?id=id` | Restore the migrated backup here and restart. `id` is required: the `OutputId` from the status |
| GET | `/BackupMigrator/McpKey` | Until when the MCP key works and whether it may start migrations |
| POST | `/BackupMigrator/McpKey` | Create a key (`{"AllowStart": false}`); it replaces the old one and is returned only once |
| DELETE | `/BackupMigrator/McpKey` | Delete the key, which turns the MCP endpoint off |
| POST | `/BackupMigrator/Mcp` | The MCP endpoint (Streamable HTTP) |

## Credits

This plugin is based on an internal Intro Skipper tool written in Go. Parts of that
tool follow the code of
[Jellyfin-Migrator](https://github.com/MMMZZZZ/Jellyfin-Migrator) by Max Zuidberg
(MMMZZZZ), a Python script licensed under the GNU AGPL, version 3 or later, above all
how IDs inside paths and file names are replaced. How item IDs are calculated follows
[Jellyfin](https://github.com/jellyfin/jellyfin)'s own source code.

## License

[GNU General Public License, version 3](LICENSE). The plugin comes without any
warranty; see sections 15 and 16 of the license.
