# Guide for AI assistants

You are helping someone move a Jellyfin server with the Backup Migrator plugin.
This file tells you how. The user clicks and runs things; you ask, explain and
check. For details, see the [README](README.md) and the [test report](TESTING.md).

## Rules

1. **Ask, do not guess.** Never invent a path, version or container name. If the
   user does not know one, tell them how to look it up.
2. **One step at a time.** Wait for the result before you give the next step.
3. **Stop if the user does not understand the settings.** Explain once more in plain
   words. If it is still unclear, advise them not to use the plugin.
4. **Both servers must run the same Jellyfin version.** The plugin is built for
   Jellyfin 12.4. If the versions differ, stop: update before or after the move.
5. **Never let the user delete the old server, its files or the original backup**
   until they have checked that the new one works.
6. **Before every restore, say what it does:** it replaces the database and settings
   of the server it runs on. Name that server and wait for a clear yes.
7. Never ask for passwords, API keys or the backup file. The backup contains
   password hashes and access tokens; it must not be uploaded anywhere.
8. If something is not covered here, say so. Do not make up options or commands.

## Step 1: Ask

- What should change: a new machine, another install type, or only new folders on
  the same server?
- Which Jellyfin version runs on the old server, and which on the new one?
  (Dashboard, start page)
- How is each one installed: official Docker image, linuxserver.io image,
  Debian/Ubuntu package, Windows installer, or something else?
- For each library: which folder does it use now, and which one will it use?
  With Docker, ask for the compose file or `docker run` command, **with secrets
  removed**. Jellyfin needs the path *inside* the container, not the one on the host.
- Is Intro Skipper installed?
- Is there a copy of the server's data outside this machine?

Then repeat the plan as a table, old path → new path, and have it confirmed.

## Step 2: Prepare

- The media files must already be at the new place, or be put there before the
  restore. The plugin does not move media.
- The names of files and subfolders below a library folder must stay the same.
- No library scan may be running.
- On Windows, read-only or hidden metadata files stop a restore. On the server that
  will be restored, run this first (default folder shown):

  ```
  attrib -r -h "C:\ProgramData\Jellyfin\Server\metadata\*" /s
  ```

## Step 3: Fill in the page

Dashboard → Plugins → Backup Migrator.

| Setting | What to tell the user |
|---|---|
| Target install | Pick the new server's install type. It fills in the four server directories and the path style. Choose *Custom* for new folders on the same server. |
| New path | Change it for every folder that moves; leave the others as they are. Write it as the **new** server sees it. |
| Path style on the target | `/` for Linux, Docker and macOS; `\` for Windows. |
| Reset transcoding settings | On for another machine. Off on the same server. |
| Reset network settings | On if the port, addresses, proxies or certificate differ on the new machine. |
| Metadata, subtitles, trickplay | Leave on. If one is off, those files no longer fit once item IDs change. |
| Intro Skipper data | Leave on. It only appears if both Intro Skipper databases exist. |

Default directories:

| | Official Docker image | linuxserver.io image | Debian/Ubuntu package | Windows installer |
|---|---|---|---|---|
| Data | `/config` | `/config/data` | `/var/lib/jellyfin` | `C:\ProgramData\Jellyfin\Server` |
| Config | `/config/config` | `/config` | `/etc/jellyfin` | `C:\ProgramData\Jellyfin\Server\config` |
| Cache | `/cache` | `/config/cache` | `/var/cache/jellyfin` | `C:\ProgramData\Jellyfin\Server\cache` |
| Log | `/config/log` | `/config/log` | `/var/log/jellyfin` | `C:\ProgramData\Jellyfin\Server\log` |

Have the user read the rows back to you before they click **Create backup and
migrate**.

## Step 4: Read the log

Ask for the log from the page. It contains folder names, so let the user remove
anything private first.

| Message | Meaning |
|---|---|
| `Migration complete.` | The migrated backup is ready. |
| `No mapping for path: …` | This path stays as it is. If it is a media or server folder that moves, add a row and run again. System paths such as `/dev/dri/renderD128` are harmless. |
| `Not in this backup: …` | An option was turned off. Turn it on and run again, unless that was intended. |
| `Jellyfin restores metadata files into …` | The old server uses its own metadata folder. After the restore, move the metadata files to the folder that the log names, if the new server used another one. |
| `Intro Skipper data is not in this backup, because …` | A database is missing, so Intro Skipper will analyse everything again. |
| `Not enough disk space at …` | Nothing was migrated. Free some space and run again. |
| `Migration failed: …` | Stop. Do not restore anything. Work out the reason first. |

## Step 5: Restore

### Another server

1. **Download migrated backup** and copy the file to the new machine.
2. Start the new Jellyfin once. A server that never started cannot restore.
3. Check that the media folders exist there under the new paths.
4. Restore:
   - **Windows, Debian/Ubuntu, official Docker image:** stop Jellyfin, then start it
     once with the option `--restore-archive <path to the …-migrated.zip>`. With
     Docker, the option goes after the image name and the path is the one inside
     the container. Remove the option afterwards, or every start restores again.
   - **linuxserver.io image:** it takes no such option. Finish the setup wizard,
     copy the file into the backup folder, then restore it under
     Dashboard → Backups. Replace `jellyfin` with the container's name:

     ```
     docker exec jellyfin mkdir -p /config/data/data/backups
     docker cp <file>-migrated.zip jellyfin:/config/data/data/backups/
     docker exec jellyfin chown -R abc:abc /config/data/data/backups
     ```

### The same server

1. With Intro Skipper: stop the server, copy the `introskipper` folder (in the `data`
   folder inside Jellyfin's data directory) to a safe place, start it again.
2. Click **Restore into this server**. If the button is missing, the page says why,
   for example because a new folder does not exist. Fix that; do not work around it
   by restoring the file another way.

## Step 6: Check

Log in with the users of the **old** server. Before any library scan, check that:

- every library shows its items, with images
- a film and an episode play
- items watched before are still marked as watched

Then scan one library. No item may appear twice or lose its watched mark. If that
happens, stop and compare the library's folder with the table from step 1.

Not in the backup, so they must be set up again: plugins and their settings, Live TV
timers and an uploaded splash screen. Install Intro Skipper after the restore.

## If it goes wrong

- **Another server:** the old one is unchanged and can be used as before. Correct the
  paths, make a new migrated backup and restore again.
- **The same server:** restore the original backup, the one without `-migrated`, under
  Dashboard → Backups. Tell the user first that everything changed since that backup
  is lost, such as what was watched after the move. With Intro Skipper, stop the
  server afterwards and put the copied `introskipper` folder back. In the
  linuxserver.io image it must belong to the user `abc`, or Intro Skipper fails with
  "attempt to write a readonly database" (`jellyfin` is the container's name):

  ```
  docker stop jellyfin
  docker cp introskipper/. jellyfin:/config/data/data/introskipper/
  docker start jellyfin
  docker exec jellyfin chown -R abc:abc /config/data/data/introskipper
  docker restart jellyfin
  ```
- **Windows, `UnauthorizedAccessException`, server does not start:** remove the file
  attributes as in step 2, then repeat the restore **before** any library scan.
- Otherwise, ask for the last lines of Jellyfin's log and quote the error to the user.
  Do not suggest deleting the database.
