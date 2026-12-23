# Tests on a real Jellyfin server

Besides the automated tests (`dotnet test`), the plugin was run inside real
Jellyfin servers. This page lists what was done, what came out, and what has not
been tested.

| | |
|---|---|
| Date | 2026-12-23 |
| Plugin | commit `00a4a9a`, Release build |
| Linux server | Jellyfin 12.4.0, image `jellyfin/jellyfin:12.4` (`sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771`) |
| linuxserver.io server | Jellyfin 12.4.0, image `lscr.io/linuxserver/jellyfin:latest`, version `12.4ubu2604-ls65` (`sha256:fde80fd0b765cc26d60ae1d61ad33c486c04c76a2f1bce0eb9abacd1febf4448`) |
| Linux host | Docker 29.10.2, linux/amd64 |
| Windows server | Jellyfin 12.4.0, portable build `jellyfin_12.4-amd64.zip` (SHA-256 `d62b5b30390213680fd1fae5484082ae27b2a778cfd40a473ad7b1e4147d75a6`) |
| Windows host | Windows 11 Pro, build 26300 |
| Automated tests on the same commit | 163 of 163 passed |

Every test used a new server (a container, or on Windows a new data folder) and was driven through the HTTP API by a
script. The scripts are not part of this repository. The media files were small
dummies, and internet metadata was switched off.

The tests were first run on 2026-12-22 with earlier versions and repeated with the
commit above. The three Intro Skipper tests that were not repeated are marked.

The first four sections below are about the official Docker image. The
linuxserver.io image, Windows and moves between them follow.

## Moving libraries and back

Setup: two movie libraries with three movies, all marked as played. One library
is in the media folder `/m/a`, the other inside the data folder at
`/config/data/rec`. One movie has a backslash in its name (`AC\DC (2001)`). Each
movie has a metadata folder with a read-only NFO file and a poster.

| Step | Result |
|---|---|
| Migrate `/m/a` → `/m/b` and `/config/data/rec` → `/m/rec`, restore into the same server | All three movies are at their new paths and still marked as played |
| Scan the libraries after the restore | No item ID changed, no item was added or lost |
| Metadata folders | Present under the new item IDs; the path inside the NFO files is updated |
| Working folder | Removed after the run |
| Saved mappings | Cleared after the restore, so they cannot be applied twice by accident |
| Migrate everything back and restore, with files of the first move still there | Same item IDs as at the start, still played, unchanged by a scan; 6 leftover files replaced |
| Migrate without metadata and trickplay images | Succeeds, and warns that existing files no longer belong to their items (this backup was not restored) |

## Transcoding and network settings

Setup: several settings in both groups were changed first, then a backup with
unchanged paths was made and restored.

| Reset options | Result after the restore |
|---|---|
| Off | All changed settings kept |
| On | Both groups are back to Jellyfin's defaults |

The two encoder path values, which Jellyfin sets itself, were left out of the
comparison.

## Refused requests

| Request | Response |
|---|---|
| Mapping without a source, no mappings | 400, ASP.NET problem object |
| Empty (`null`) mapping | 400 with a message |
| Relative target path | 400 with a message |
| Same folder mapped to two targets | 400 with a message |
| No body | 415 |
| Cancel while nothing runs | 409 |
| Restore without a migrated backup | 409 |
| Start during a library scan | 409 |
| Start while a migration runs | 409 |

## Cancelling and interruptions

| Situation | Result |
|---|---|
| Cancel while 30,000 files are being unpacked | Stopped after 0.03 s; only Jellyfin's own backup is left; the next run succeeds |
| Status request with the ID of an older run | Returns the whole log of the new run |
| Cancel a second run after a successful first one | The first migrated backup can still be downloaded, also after a server restart |
| Working folder left over from an interrupted run (created by hand) | Removed when the server starts |
| Too little disk space (5.3 GB free, about 5.9 GB needed) | Refused before unpacking, with both numbers in the message; Jellyfin's own backup is kept |

## linuxserver.io image

| Test | Result |
|---|---|
| Detected folders and install type | `/config/data`, `/config`, `/config/cache` and `/config/log`; recognised as the linuxserver.io image |
| Move two libraries (one inside the data folder), restore, scan | All three movies at their new paths, still played, no item ID changed by the scan; metadata folders and the paths in the NFO files are updated |
| Move everything back and restore | Same item IDs as at the start, still played; 6 leftover files replaced |
| Kill the container while unpacking (2,757 files written) | The next start removes the working folder and still offers the earlier migrated backup; the next run succeeds |
| Official image → linuxserver.io, with the target folders from the plugin's own list | All three movies still played, same item IDs, unchanged by a scan; metadata found |
| linuxserver.io → official image, with both resets on | The same |

The image starts Jellyfin with a fixed command, so `--restore-archive` cannot be
passed to the container. Two other ways to restore were tested, and both worked:

- Finish the setup wizard, create the folder `/config/data/data/backups` (a new
  server does not have it yet), copy the migrated backup into it, give both to
  the user `abc`, and restore it through the same API call that
  Dashboard → Backups uses.
- Stop the `svc-jellyfin` service inside the container, start Jellyfin once by
  hand as user `abc` with the image's `JELLYFIN_*` variables and
  `--restore-archive`, then restart the container.

## Windows

The server ran directly on Windows, started from the portable build with its own
data, cache and log folders.

| Test | Result |
|---|---|
| Move two libraries (one inside the data folder), restore, scan | All three movies at their new paths, still played, no item ID changed by the scan; metadata folders and the paths in the NFO files are updated |
| Same, with one source typed in capitals and one with forward slashes | Matched like the original spelling |
| Folder name with umlauts and `&` | Kept |
| Move everything back and restore | Same item IDs as at the start, still played; 6 leftover files replaced |
| Reset transcoding settings off / on, restored | Kept / back to defaults |
| Reset network settings on | The migrated backup no longer holds the changed values (this backup was not restored on Windows, but see the next section) |
| Relative path, Linux path with the Windows path style, one folder with two targets, incomplete requests | 400, or 415 without a body |
| Cancel or restore with nothing there, start during a scan, start twice | 409 |
| Cancel while 20,000 files are being unpacked | Stopped and cleaned up; only Jellyfin's own backup is left |
| Cancel a second run after a successful first one | The first migrated backup stays available |
| Kill the server process while unpacking (1,008 files written) | The next start removes the working folder and still offers the earlier migrated backup; the next run succeeds |

### Read-only and hidden files stop a restore on Windows

Jellyfin's restore cannot overwrite a file that has the read-only attribute on
Windows. It stops with `UnauthorizedAccessException` and the server does not
come up. This happens with Jellyfin's own backups too, not only with migrated
ones. Windows refuses to overwrite hidden files in the same way, and Jellyfin
can be set to hide the metadata files it saves; that was only checked with
sample files, not with a restore.

To avoid it, remove both attributes from the metadata folder before restoring:

```
attrib -r -h "C:\ProgramData\Jellyfin\Server\metadata\*" /s
```

If a restore has already stopped this way, remove the attributes and **repeat the
restore before a library scan runs**. Jellyfin restores the settings and library
folders first and the database last. After a stopped restore of a migrated backup
the libraries therefore already point to the new paths, while the database still
has the old ones, and a scan could add the items again without their watch state.

The test used an unmigrated backup, where the paths are the same. There a normal
start brought the server back with all items and the watch state, and the
restore worked after the attribute was removed.

## Intro Skipper data

Tested with Intro Skipper built from its commit `19399bd9`. Rows marked with * were
only tested on 2026-12-22, with the version that added this feature. Setup: one season with four
generated episodes that share a 40-second intro. Intro Skipper found the intro in
all of them; one episode was then disabled. That gave 4 segments, 20 analysis
records and 32 cache entries. Media files were copied with their modification dates.

| Test | Result |
|---|---|
| Move the library and restore into the same server, on Docker and on Windows | All rows belong to the episodes' new IDs, otherwise identical; both databases pass SQLite's integrity check |
| Scan and run Intro Skipper's detection again, on both | Nothing changed, so the cache and records were accepted |
| Move back on Windows * | All rows belong to the original IDs again |
| Windows → new Docker server, Intro Skipper installed after the restore, then scan and detection * | The same: all rows identical, nothing analysed again |
| Restore into the same server while Intro Skipper is detecting, on Docker and on Windows | The restore completes; all rows identical, also after another scan and detection |
| Restore onto a Docker server that already had Intro Skipper, but not Backup Migrator, and was killed, which left a write-ahead log behind | The same |
| Control: move without Intro Skipper data * | All 57 rows belong to items that no longer exist |

Not tested: a large cache.

## Undoing a move

Tested on Windows, the official Docker image and the linuxserver.io image, with the
season from the section above and three of its four episodes marked as watched. The
steps are those in the README: copy the `introskipper` folder, move the library,
restore the migrated backup, then restore the original backup through the API call
that Dashboard → Backups uses, and replace the folder with the copy.

| Test | Result |
|---|---|
| Items after restoring the original backup | Same item IDs, paths and watch state as before the move, unchanged by a scan |
| Episode marked as watched after the move | Unwatched again; changes made after the backup are lost |
| Intro Skipper data before the folder is replaced | All 57 rows belong to items that do not exist |
| Intro Skipper data after the folder is replaced | Identical to before the move; a scan and another detection changed nothing |
| Control on Docker: folder not replaced, then scan and detection | All episodes are analysed again; the 57 old rows are still there |
| linuxserver.io, folder copied back with `docker cp` and left to `root` | Intro Skipper cannot write to its databases; giving the folder to `abc` avoids this |

## Restoring into the wrong server

Tested on Windows. Each migrated backup was made on the server itself, for the
target in the first column.

| Target | Result of restoring it into this server |
|---|---|
| Docker (Linux paths), also after a server restart | 409 with the reason; the server keeps running unchanged |
| Another Windows data directory | The same |
| A media folder that does not exist | The same |
| An unreachable network share | The same, after 21 s; the status request still takes 0.02 s |
| This server, folders exist | Restored |

Dashboard → Backups lists none of the migrated backups, and Jellyfin's own restore
request does not find them by name. All of them can be downloaded.

## Between Windows and the official Docker image

One server was moved from Windows to a new Docker container, and from there to
a second new Windows server. Both restores followed the README: start the new
server once, stop it, then start it with `--restore-archive`.

| Step | Result |
|---|---|
| Windows → Docker, with both resets on | All three movies at their Linux paths, still played, no item ID changed by a scan; metadata at the new IDs, NFO paths converted |
| Network settings | The Windows server's own port and bind address were replaced by the defaults, so the container could be reached |
| Docker → Windows | All three movies at their Windows paths, still played, no item ID changed by a scan; NFO paths converted back |
| Item IDs | The same as on the first Windows server |

## Between Windows and the linuxserver.io image

The same round trip, with the target folders from the plugin's own list. In the
container the backup was restored through the API call that Dashboard → Backups
uses, on the new Windows server with `--restore-archive`.

| Step | Result |
|---|---|
| Windows → linuxserver.io, with both resets on | All three movies at their Linux paths, still played, no item ID changed by a scan; metadata at the new IDs, NFO paths converted |
| Network settings | The Windows server's own port and bind address were replaced by the defaults |
| linuxserver.io → Windows | All three movies at their Windows paths, still played, no item ID changed by a scan; NFO paths converted back |
| Item IDs | The same as on the first Windows server |

## Not tested on a real server

- Two separate machines: the Windows and Docker servers ran on the same PC.
- macOS, Linux packages, and the Windows installer with its service and tray app.
- Media on network shares (`\\server\share`) and mapped drives. Only an unreachable
  share was tried.
- Large libraries, real media, TV shows, music, and real trickplay images or
  extracted subtitles.
- A metadata folder outside the data folder.
- Killing the server while the migrated backup is being written.
- Too little disk space on Windows.
- Backups and working folder on different disks.
- The settings page. It was only checked in a browser with made-up server
  responses, on an earlier build.
- Jellyfin versions other than 12.4.0.
