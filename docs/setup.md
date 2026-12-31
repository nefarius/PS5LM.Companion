# Console setup

`setup` prepares a jailbroken console that runs only Payload Manager. Every step can be repeated: what is already there is
skipped.

```sh
dotnet PS5LM.Companion.App.dll setup --host <console> --variant ps5lm|ps5lmplus [options]
dotnet PS5LM.Companion.App.dll setup --verify-manifest
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  setup --host <console> --variant ps5lm|ps5lmplus [options]
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  setup --verify-manifest
```

The `docker` lines use the published [`containinger/ps5lm-companion`](https://hub.docker.com/r/containinger/ps5lm-companion) image. `-it` keeps the coloured report. `--pull always` fetches the current `:latest` before the command runs. The `dotnet` lines are for a build from source.

| Option | Purpose |
|---|---|
| `--host` | Console IP or host name (required) |
| `--variant` | `ps5lm` (`PPSA99575`) or `ps5lmplus` (`PPSA99581`). Without it a terminal is asked; otherwise use `--skip-app` |
| `--skip-app` | Payloads only: no app install, no OnionHEN allow-list edit |
| `--upgrade-payload-manager` | Upgrade an older Payload Manager without a prompt |
| `--force` | Upload payloads and extra files again, reinstall the app |
| `--payload-manager-url` | When Payload Manager is not on port 8084 of the host |
| `--ftp-port` | ftpsrv port, default 2121 |
| `--manifest <file>` | Use another manifest (same JSON shape as `setup-manifest.json`) |
| `--cache <dir>` | Download cache, default `{Companion__DataDirectory}/setup-cache` |
| `--verify-manifest` | Download every artifact and check its SHA-256; needs no console |

In a container, mount `/data` so downloads are cached, and pass `--upgrade-payload-manager` because there is no terminal to ask.

Exit codes: `0` nothing failed, `1` bad arguments or manifest, `2` a component is not working.

## Steps

1. Payload Manager must answer on port 8084 and be 0.6.0 or newer. An older one is upgraded (below), after consent.
   If its boot autoload is still running, setup waits for that list to finish before the upgrade, the uploads or any launch.
   The wait is five minutes plus the countdown `/autoload_status` reports. Past that, setup stops and nothing is sent: let the
   list finish, or abort it in Payload Manager, then run setup again. A status that cannot be read does not block.
2. List what Payload Manager stores and compare it with the manifest.
3. Download missing payloads, verify the SHA-256, upload each as `<id>.elf` (slot `local/<id>`).
4. Enable autoload once the kstuff decision below is known. The steady list is the payloads in order with at least a 3 s
   pause between every step, including entries you already had: elfldr (6 s), kstuff-lite (8 s), ftpsrv, VoidShell,
   OnionHEN (25 s), ShadowMountPlus (5 s), PS5 Web File Manager. A longer pause on a payload in the manifest is kept.
   Payload Manager's own countdown (`AUTOLOAD_DELAY`) is raised to 10 s when it is shorter; a longer countdown is left as
   it is. Payload Manager accepts at most 4094 bytes. A longer list, pauses included, is left unchanged and the report says
   to shorten the existing entries. On OnionHEN v0.9.x, kstuff-lite is left out of the list, and an existing
   `local/kstuff-lite` entry is removed, while `/data/OnionHEN/config.ini` does not exist: OnionHEN would otherwise load
   its bundled copy as well. The entry comes back in the same run once the file exists and `[kstuff] autoload` is false.
   OnionHEN v1.0 or newer does not bundle kstuff, so kstuff-lite stays in the list on a fresh console too. Plain `update`
   does not rewrite this list or the countdown. [`update --settings`](update.md#boot-settings) does, on one console or a
   whole fleet, and leaves a payload that is already running until the next boot. The switch is written before the list,
   so the two cannot disagree.
5. Launch what this boot can run safely. elfldr and ftpsrv go first: neither needs kstuff, and ftpsrv is how the config is
   read. If elfldr does not come up, launching stops. Payload Manager sends everything through elfldr and cannot start it.
   The path depends on the stored OnionHEN (slot revision, or SHA-256 of the ELF against the pin when the slot is
   `local/onionhen`):
   - OnionHEN v1.0 or newer (the pin). kstuff-lite is sent first, then VoidShell, OnionHEN and the rest. Setup waits up
     to 60 s for `/data/OnionHEN/config.ini` when FTP is up and the file does not exist yet, so the allow-list edit can
     succeed on a first run. `[kstuff] autoload` and `/data/OnionHEN/no_kstuff` are not written: v1.x does not read them.
     OnionHEN is not sent until a kstuff process is up.
   - OnionHEN v0.9.x, config already exists. Bundled kstuff is switched off, then kstuff-lite, VoidShell, OnionHEN and
     the rest are sent. Anything already running is skipped.
   - OnionHEN v0.9.x, config does not exist yet and no kstuff is running. This is a fresh console still on v0.9.0.
     kstuff-lite is not sent. OnionHEN is, so its bundled kstuff-lite 1.11 is the one kstuff for this boot. Setup waits
     up to 60 s for that process and for OnionHEN to create the config, then switches the bundled copy off for later
     boots and sends VoidShell, ShadowMountPlus and the Web File Manager. VoidShell is not sent unless a kstuff process
     is up.
   - OnionHEN v0.9.x, kstuff already running and the config still does not exist. OnionHEN is not sent: it would load a
     second kstuff. The report says to reboot, then run setup again. The autoload list saved here has no kstuff-lite, so
     that reboot starts only the bundled copy.
   If kstuff-lite did not resolve, or it was sent and did not become ready, OnionHEN and everything after it are not sent.
   A manifest without kstuff-lite does not wait for it. `update` uses the same refusal when it launches a payload: it will
   not send a second kstuff, and it will not send OnionHEN v1.x unless kstuff is already running. On v0.9.x it will not
   send OnionHEN while a kstuff is running and the bundled copy is not confirmed off. It reads the process list and the
   config again immediately before each send.
6. Place extra files over FTP (VoidShell's `index.html` to `/data/voidshell/www/index.html`). Uploaded as `.part`, then renamed.
   Skipped when the size on the console matches (FTP cannot hash).
7. Switch off OnionHEN's bundled kstuff, even with `--skip-app`, when the stored OnionHEN is v0.9.x, the manifest includes
   kstuff-lite and the payload is stored. On a console whose config already exists, the edit happens after ftpsrv is
   answering and before OnionHEN is sent. On a fresh v0.9.x console it happens after OnionHEN has created the file. Sets
   `[kstuff] autoload=false` in `/data/OnionHEN/config.ini` (that is what v0.9.0 reads) and writes an empty
   `/data/OnionHEN/no_kstuff`, which is what the Toolbox writes alongside the key. OnionHEN v1.0 or newer does not bundle
   kstuff and does not read those keys, so they are left unchanged. The first edit in the run saves `config.ini.bak`; the
   allow-list edit below does not replace it. Setup does not invent a config. On v0.9.x a missing file stays a warning and
   the autoload list omits kstuff-lite until the file exists. ftpsrv not answering leaves the kstuff-lite entry as it was.
   `update --settings` and the dashboard's Fix settings do not edit the switch when kstuff-lite is not stored.
8. Add the app's title ID to `exact_title_ids` in `[app_jailbreak]` of `/data/OnionHEN/config.ini`, after writing `config.ini.bak`
   when step 7 did not already. A missing file, section or key, or a bracketed list, is only a warning and nothing is changed.
9. Install the app when it is not already there. A new install is uploaded to `/data/ps5lm-companion/staging/<title>` and renamed
   into `/data/homebrew/<title>`, so ShadowMountPlus never scans a half-copied app. An app that is already installed is left in
   place, including when its `param.json` differs from the pin, and the report points at [`update --apps`](update.md).
   `setup --force` overwrites that app in place with `param.json` last; nothing is deleted, so models in the folder stay.
   After each upload of `eboot.bin` or `sce_module/libc.prx`, setup and `update --apps` try `CHMOD 755` on that file
   (and `SITE CHMOD` if the server answers 500 or 502), on the same console that received the upload. A refused mode
   is a warning that names the file, and the install continues.
10. Wait up to 3 minutes for ShadowMountPlus to register the title (VoidShell's library, else its log
    `/data/shadowmount/debug.log`). Nothing can force a scan; ShadowMountPlus pauses while a game runs. When
    ShadowMountPlus is not running, setup says so and does not wait, and it does not ask VoidShell to rescan.
11. Report: Payload Manager, autoload, each payload (port or process), the VoidShell dashboard page.

## From the web interface

The dashboard runs the same setup as the CLI. Open **Setup and updates** (`/maintenance`) or use **Set up fresh console** on the overview.
Enter the host, pick the app (or skip it) and optionally keep **Add console to companion when setup finishes** checked with a name, id, description and location. The console is added only when setup finished without a failure. The job runs in the background, one per console and host, and its log and per-line report stay on the page. Jobs are kept in memory only (the last 25) and are cancelled when the companion stops.
The web run never prompts: steps that need a confirmation on the CLI are reported and skipped.

REST: `GET /api/provisioning/manifest`, `GET /api/provisioning/jobs`, `GET /api/provisioning/jobs/{jobId}`, `POST /api/provisioning/setup` (202 with `Location`; 400 invalid, 409 conflict) and `POST /api/provisioning/jobs/{jobId}/cancel`.

## Boot timing

Payload Manager does not wait for a payload to become ready. It sends the ELF to `127.0.0.1:9021` and then waits 500 ms plus the
`!ms` pause in the list (`src/autoload.c` and `src/ps5_launcher.c` in itsPLK/ps5-payload-manager v0.6.6). As of v0.6.4,
`connect_loader` retries `ECONNREFUSED` every 250 ms for up to 5000 ms; any other connect error still fails immediately. The
pauses below are what give each step time to finish before the next ELF is sent. From Payload Manager's own 10 s countdown, the
chain is about a minute.

| After | Pause | Why |
|---|---|---|
| elfldr | 6 s | The new elfldr kills the old one (1 s per attempt) and retries a failed bind of port 9021 every 3 s (`socksrv.c` in ps5-payload-dev/elfldr v0.28). The Y2JB autoloader asks for 4 s after a replacement elfldr. Payload Manager's 5 s `ECONNREFUSED` retry can still run out while that bind retry is in progress, and 3 s was already short enough for kstuff-lite to hit a closed port and be skipped. |
| kstuff-lite | 8 s | Kernel patching. ShadowMountPlus needs kstuff already active, and OnionHEN gives its own copy up to 15 s before it gives up. |
| ftpsrv, VoidShell | 3 s | Light services. They do not touch ShellUI, and they are up before OnionHEN, so FTP and the shell still answer if OnionHEN freezes the home screen. The OnionHEN log is `/data/OnionHEN/OnionHEN.log`. |
| OnionHEN | 25 s | Startup is sequential: private loader on 9020 (up to 10 s), util (up to 15 s), kstuff on v0.9.x only, daemon (up to 20 s), then the ShellUI injection (`launch_pipeline.c` in aydencharles/onionHEN). v1.0.0-beta4 removed the fixed 3 s startup sleep. The current pin v1.1.0 does not bundle kstuff; since v1.0.0-beta5 it waits up to 30 s for kstuff and then stops. A log on [onionHEN#119](https://github.com/aydencharles/onionHEN/issues/119) shows about 13 s from "Activating toolbox" to a ShellUI crash. The owner of [onionHEN#92](https://github.com/aydencharles/onionHEN/issues/92) asks for a delay before OnionHEN and no controller input while it loads. ShadowMountPlus, which starts scanning disks immediately, waits until that window has passed, so this pause stays at 25 s. |
| ShadowMountPlus | 5 s | Its first scan and mounts are disk-heavy, so they come after OnionHEN has injected. |

That is the boot order for a console on the current pin. OnionHEN v1.1.0 needs kstuff-lite already running, so a first
setup sends kstuff-lite before VoidShell and OnionHEN. A console still on OnionHEN v0.9.0 whose `config.ini` does not exist
yet sends OnionHEN before VoidShell, and does not send kstuff-lite, because the bundled copy is the one kstuff for that boot.
The list above is what the following boot uses, once the bundled copy has been switched off.

Payload Manager 0.6.0 is the oldest build whose `get_config` reports `AUTOLOAD_DELAY`. An older manager is not given a new list.
The same 0.6.0 build is the first whose `/autoload_status` names the run (`waiting`, `countdown`, `executing`, and the finished states).
0.5.x answers with the countdown seconds only, so a countdown above zero is waited out and a list that is already sending payloads is not visible.
OnionHEN 0.9.0 is the oldest build that reads `[kstuff] autoload`. Uploading the pin in this run or matching its SHA-256
makes boot settings use the manifest version. Known prior v1 digests, including v1.0.0-beta9 and v1.0.0-beta10, still identify builds that
require external kstuff. These digest matches take precedence over a stale slot revision (an FTP replace can leave
`repo/onionhen@v0.9.0` around a v1 ELF). With no match, a verified ELF follows its slot revision if it has one; a
`local/onionhen` slot without a revision is treated as v0.9.x. A SHA-256 compare of the stored ELF needs no download.
When that ELF cannot be read or verified over FTP, the model is unverified regardless of slot
revision: bundled kstuff is left as it is, and autoload is not enabled or rewritten. Check does not
recommend adding kstuff-lite to the autoload list while the build stays unverified. Companion-initiated
launch may still send OnionHEN with no kstuff running when `config.ini` is missing and the inventory slot
names v0.9.x (with a v0.9.x manifest pin) or an older build such as `repo/onionhen@v0.0.13`.

One kstuff only. OnionHEN v1.1.0 does not bundle kstuff and requires the pinned kstuff-lite to be loaded first. OnionHEN
v0.9.0 bundles kstuff-lite 1.11, the same build this manifest pins, and loads it unless `[kstuff] autoload` is false or
`/mnt/usb0/no_kstuff` exists. A `/data/OnionHEN/no_kstuff` file on its own does nothing; the Toolbox writes it when it
flips the config key, which is why setup writes both on v0.9.x. A second kstuff is a reported cause of kernel panics
([PS5 JB Guide](https://ps5-jb-guide.vercel.app/en/erros/duplicate-hen-kstuff-autoload),
[onionHEN#109](https://github.com/aydencharles/onionHEN/issues/109)). Setup keeps the external kstuff-lite; on v0.9.x it
turns the bundled copy off, and on v1.x there is no bundled copy.

## OnionHEN v1.1.0 settings

[OnionHEN v1.1.0](https://github.com/aydencharles/onionHEN/releases/tag/v1.1.0) adds Toolbox support up to firmware 14.42
and fixes multi-version XML game patch parsing ([onionHEN#195](https://github.com/aydencharles/onionHEN/issues/195)); existing
settings, cheats, patches and the 120 Hz allowlist carry over from beta10. Since
[v1.0.0-beta10](https://github.com/aydencharles/onionHEN/releases/tag/v1.0.0-beta10), forced 120 Hz
output applies only to titles selected under **Game Tools → 120Hz & HFR/VRR → 120Hz Allowlist**. After upgrading from
beta9, a missing or empty list leaves every title at its native output, even if **Force 120Hz output** is enabled.
Companion does not manage `display.force_120hz_include`; it is separate from the `[app_jailbreak]` title list setup edits.
Upstream still lists [onionHEN#192](https://github.com/aydencharles/onionHEN/issues/192) as a known Rest Mode issue:
the Toolbox may fail to return after wake, sometimes freezing the system UI or showing a system software error.

Existing OnionHEN plugins (`v0.0.1` / `v0.0.2`) should be upgraded to `v0.0.3` by hand. The companion does not manage them.

## Payload Manager upgrade

Payload Manager 0.5.x and 0.6.x look in `/data/pldmgr/payloads/pldmgr/` at startup for a newer `pldmgr*.elf` and hand off to it.
On 0.5.x, setup uploads `pldmgr_v0.6.6.elf` through Payload Manager's HTTP upload (the `_vX.Y.Z` suffix puts it in that folder).
Payload Manager 0.6.x rejects `pldmgr*` filenames over `/manage:upload`, so setup and `update` write `pldmgr_v0.6.6.elf` over FTP
into `/data/pldmgr/payloads/pldmgr/` instead. Either way, storing it there makes the upgrade survive reboots.
To switch now it then:

1. makes sure elfldr listens on 9021 (stores and launches it through the old manager if not);
2. only then shuts the old manager down and waits for port 8084 to close;
3. sends the new file to elfldr on 9021 and waits up to 60 s for `/version`;
4. if `AUTOLOAD_ENABLED` is on, aborts the new manager's startup autoload (`POST /abort`) so it does not re-launch
   already-running payloads (such as a second `kstuff`) while leaving saved boot autoload settings intact.

If step 3 fails, Payload Manager stays down until the console starts its autoloader again, then it comes up as the new version.
Setup says so and exits with 2. If step 1 fails, nothing is shut down.

## The manifest

`src/PS5LM.Companion.Core/Setup/setup-manifest.json` is embedded in the build. Each entry has a direct GitHub release URL and the
SHA-256 from the release asset. A payload marked `"optional": true` is reported as a warning (with its `optionalNote`) instead of a
failure when it is not up at the end. The stock `voidshell` entry is not optional: setup exits 2 if that fork is not up, and the
companion requires its API at runtime. A payload can list `files` (URL, SHA-256, absolute target under `/data/`) that go over FTP.
To update a version, follow [Bumping a pin](#bumping-a-pin).

## VoidShell fork build

The pinned fork is a required companion dependency. Upstream VoidShell is not a supported substitute for app check, launch,
firmware or `update --apps`.

Upstream VoidShell v1.1.1 imports `sceAppInstUtilAppInstallTitleDir` statically. Firmware such as 13.40 does not export it, so the
loader logs `Unable to resolve 'sceAppInstUtilAppInstallTitleDir'` and the payload exits before `main()` (found with klogsrv, kernel
log on port 3232). The upstream fix ([amilarajans/voidshell#2](https://github.com/amilarajans/voidshell/pull/2)) has had no response,
so the manifest uses the reproducible fork build [nefarius/voidshell `v1.4.2`](https://github.com/nefarius/voidshell/releases/tag/v1.4.2)
(Docker build, ps5-payload-sdk v0.45). It also adds `running_app` to `/api/stats`, the running title regardless of focus,
which the companion uses for the app check, `firmware` (e.g. `13.40`), the console's system software version shown on the overview tiles and
the status page, and working `/api/processes` and `/api/kill` endpoints on PS5 (`KERN_PROC_PROC` instead of `KERN_PROC_ALL`). Verified on FW 13.40 and 10.00.
The JSON `version` field stays frozen at `V1.1`. From `v1.1.1-nefarius.4` the fork also reports `semver`, which the companion treats as the release identity.
`v1.2.0` keeps those fields and also puts `semver` on `/api/stats`. `v1.3.0` keeps that contract and stops a running VoidShell before it binds port 7007: it names itself `voidshell.elf`, writes `/data/voidshell/voidshell.pid` only after the bind succeeds, and unlinks that file only when it still holds its own pid.

`v1.4.0` adds `POST /api/launch?wait=1&timeout_ms=10000`. A confirmed launch means the requested title is running, not that a model is ready. Older builds ignore the query and return a queue acknowledgement without confirmation. Companion sends just one request.

`v1.4.1` fixes remote launch when PS5 UserService has not been initialized (`0x80960002`, reported as “no foreground user” by `v1.4.0`).

`v1.4.2` fixes REST/PKG listener wake/restart races and self-heals PS5 `SceNet` socket invalidations (`errno 163`) without spinning CPU, joins background threads cleanly on `SIGTERM`, switches main-loop waits to `CLOCK_MONOTONIC`, and hardens HTTP/PKG parsing and mutex hygiene.

Consoles still on `v1.4.1`, `v1.4.0`, `v1.3.0`, `v1.2.0`, `v1.1.1-nefarius.5` or older fork builds keep working: the companion reads `semver` from `/api/version` when present and falls back to the frozen `version`. `update --restart` still stops the running copy through that pid file, matching either elfldr's `payload.elf` name or `voidshell.elf`. The dashboard flags a live VoidShell only when it is older than the pin.

**Upgrading from an older fork pin.** A normal `setup` rerun skips payloads that are already on the console, so it keeps the old
build. Run [`update --restart`](update.md) to upload the new `voidshell.elf` and `index.html`, stop the running VoidShell, and launch the uploaded build:

```sh
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  update --host <console> --restart
```

`setup --force` uploads those files again and leaves the running copy in place. Reboot the console afterwards so autoload starts the uploaded build.

If the restart reports that another copy still holds the port, reboot the console. The copy that still answers keeps port 7007, and autoload after the reboot starts the uploaded build.

To go back to upstream once it ships the fix: repin `version`, `url`, `sha256` and the `index.html` entry of `voidshell` in the manifest,
then run `setup --verify-manifest`. Leave `voidshell` required. A custom manifest may mark a different payload `"optional": true`
so a failed start is a warning; that does not make the companion work without VoidShell.

## ftpsrv fork build

The manifest pins the reproducible fork build
[nefarius/ftpsrv `v0.23-nefarius.4`](https://github.com/nefarius/ftpsrv/releases/tag/v0.23-nefarius.4):
upstream [v0.23](https://github.com/ps5-payload-dev/ftpsrv/releases/tag/v0.23) (kernel offsets for firmware 14.00 to
14.23, active-mode transfers, `PASV`/`PORT` switching, FTP bounce rejection, `APPE` creating a missing file, and
partial-transfer recovery) with BFS-accelerated uploads from
[ps5-payload-dev/ftpsrv#34](https://github.com/ps5-payload-dev/ftpsrv/pull/34), `fsync` durability on internal SSD
`STOR`/`APPE`/`RNTO` mutations and their parent directories, graceful `SIGTERM` self-replace handoff that wakes
idle and passive-waiting sessions and drains in-flight transfers using a `CLOCK_MONOTONIC` condvar, 30 s control write
timeouts, and listener `POLLERR`/`POLLHUP`/`POLLNVAL` rebind recovery. `sceFsBfsExtendFile` is resolved with `dlopen`/`dlsym` so a missing
`libSceFsInternalForVsh` export does not prevent `ftpsrv` from starting. Offset-zero `STOR` on the internal SSD uses
BFS preallocation and zero-extra-copy receives for both new and overwritten files. `APPE` without `REST` starts at the
size of the opened file, and a failed upload does not extend a file when `REST` is past EOF. Built with `-O2` and
ps5-payload-sdk v0.45 in Docker.

The fork stays pinned because #34 is not merged yet: internal SSD `STOR` of a new empty file (the companion's
`{model}.part` uploads) preallocates on BFS and overlaps TCP reception with disk writes. Uploads to the app sandbox,
M.2 and USB still use ordinary writes. The MLSD, `RETR` and `DELE` behaviour the companion relies on is unchanged.
The recorded fixtures under `Fixtures/ftpsrv/0.22-nefarius.2` were captured from `v0.22-nefarius.2`; MLSD is unchanged
in this pin. Unlike VoidShell, the fork is not a hard requirement: upstream ftpsrv works, it is just slower on
internal storage.

To put the pinned build on a console that already runs another ftpsrv, run [`update --restart`](update.md). ftpsrv
stops any other `ftpsrv.elf` when it starts, so the new copy takes over without a reboot and without waiting for a
running title. If ftpsrv is dead, plain `update` uploads and launches the pinned build through Payload Manager.

To go back to upstream once it ships the BFS upload path, repin `version`, `url` and `sha256` of `ftpsrv` and run
`setup --verify-manifest`.

PS5LM 0.11.0 through 0.13.0 also ship `/app0/payloads/ps5lm-ftpsrv.elf`. That helper binds `127.0.0.1:2123` only, uses the
process name `ps5lm-ftpsrv`, starts on demand for the app's own `/data` writes, and only stops a previous
`ps5lm-ftpsrv`. It has no settings or environment switch, and none is needed: the companion's LAN FTP stays
`nefarius/ftpsrv` (`ftpsrv.elf` on port 2121). Ready checks and `update --restart` match the process name
`ftpsrv.elf` exactly, so a running `ps5lm-ftpsrv` is not treated as the companion FTP server.

## ShadowMountPlus configuration

The manifest pins ShadowMountPlus [1.7beta13b](https://github.com/drakmor/ShadowMountPlus/releases/tag/1.17beta13b)
(exact upstream tag `1.17beta13b`, release display `1.7beta13b`). Its scanner adds missing execute bits to folder-game
`eboot.bin` and `.prx`/`.sprx` modules on supported writable local UFS or BFS sources, including eligible nullfs views.
It skips images, read-only sources and symlinks. This does not replace Companion's upload-time `CHMOD` or change the
[handoff gates](update.md#what-it-does).

Both 1.7beta12 and 1.7beta13b use configuration format v2. The first launch of either build converts an existing v1
`/data/shadowmount/config.ini`, `autotune.ini` and `smb.json` into `config.ini` (global settings and SMB connections) plus
`profiles.ini` (per game and image). The originals stay in `/data/shadowmount/config-v1-backup/`. Moving between these two
pins does not require restoring v1 files. For an older build that uses v1, see [Rolling back ShadowMountPlus](update.md#rolling-back-shadowmountplus-to-configuration-v1).
A `setup` rerun leaves the stored payload in place, so it cannot roll back either v2 pin.

Companion does not edit these files. Setup waits for VoidShell to list the title, and reads `/data/shadowmount/debug.log`
for an `installed game` line only when VoidShell does not list it.

## PS5 Web File Manager

The manifest pins [v1.18](https://github.com/owendswang/ps5-web-file-manager/releases/tag/v1.18). Its separate
`wfm-7zip-helper.elf` (upstream v26.06-1) remains unmanaged: Companion does not install, update, or check it.
The ready check opens a TCP connection to port 8888 and waits up to 30 s. It passes when any service
accepts that connection; it does not verify the HTTP service, its version, or the helper. When 8888 is already
taken, the payload tries the next free port, starting at 8889. The check cannot discover that port and can report
ready just because the other listener accepts connections on 8888.

## Bumping a pin

1. Change `version`, `url` and `sha256` in `setup-manifest.json` (`gh release view <tag> --json assets` shows digests), and the
   matching `files` entry when the payload ships one. When the pin is an OnionHEN v1.x upgrade, add the previous pin's
   `sha256` to `KnownExternalOnionHenSha256` in `BootSettings.cs` so consoles that still store the old ELF keep kstuff-lite in
   autoload until `update` replaces the file.
2. Run `setup --verify-manifest`. It downloads every pinned URL and checks the hash.
3. Refresh the recorded responses under `tests/PS5LM.Companion.Tests/Fixtures/<upstream>/<version>/` and the `SOURCE.md` in that
   folder (upstream version, date, how it was captured). The contract tests run the real clients against those files.
4. Run `setup` against a test console. The contract tests cannot see hardware-only behaviour (the jailbreak, kstuff, the elfldr hand-off).

A weekly workflow (`.github/workflows/upstream-drift.yml`) re-runs `--verify-manifest` and compares each pinned release tag with the
upstream's latest tag. A mismatch opens or updates one "Upstream drift" issue. It is not part of pull-request CI, so a third-party
outage cannot fail a pull request.

## App versions on one companion

A cluster can keep consoles on PS5LM 0.9.1, 0.10.0, 0.11.0, 0.12.0 and 0.13.0 at the same time. The companion reads each console's
`/data/homebrew/<title>/sce_sys/param.json` and uses its `contentVersion` (`01.009.001` is 0.9.1, `01.011.000` is 0.11.0,
`01.012.000` is 0.12.0, and `01.013.000` is 0.13.0).

| Installed PS5LM | Where the companion looks for state |
|---|---|
| 0.9.1 or 0.10.0 | `/data/PS5LM` only |
| 0.11.0 or newer | `/data/PS5LM`, and the app's own storage at `/mnt/sandbox/PPSA99575_000/download0/PS5LM` (the app sees `/download0/PS5LM`) when the HEN keeps `/data` closed |
| Missing or unreadable `param.json` | Both of those folders. `/data/PS5LM` wins when both hold state and the `app.log` times are missing or equal |

When PS5LM 0.11.0 or newer has state in both folders, the one with the newer `app.log` is the one in use. PS5LM Plus is unchanged: it already used its own storage (`PPSA99581`) whenever `/data` was closed, on every version this companion supports.

0.12.0 keeps the same state paths, command files, port 8081, `app.log` GPU line and `/metrics` counters as 0.11.0.
`param.json` still names `PPSA99575` and adds PS5 Pro / flexible-memory fields the companion does not need to read.
The planner may choose the asymmetric KV cache `q8_0/q4_0` on PS5LM 0.12.0 or newer. An older PS5LM, PS5LM Plus, or a
console whose version cannot be read, keeps `f16`, `q8_0` and `q4_0`. An explicit `"kv_type": "q8_0/q4_0"` in
`settings.json` is still honoured when the version cannot be read.

The [0.13.0 pin](https://github.com/cobanov/PS5LM/releases/tag/v0.13.0) is for new installs. It keeps title ID
`PPSA99575`, both state paths, port 8081, the command-file names, the `app.log` GPU line, and the `/metrics` counters.
Its new MoE streaming mode is considered by the [Downloads fit estimate](downloads.md#streamed-moe-estimates) only
when the installed version is known to support it.

On all supported app versions, Companion publishes `load`, `unload`, and `quit` over FTP by writing a sibling
`.tmp` file and renaming it to the command name. This keeps the app from reading a partially uploaded command.
An unsuccessful write or rename triggers a best-effort cleanup of the temporary file. This also applies to the
`quit` used by `update --apps --restart-apps`.

`setup` does not move a console to the pinned app. `update --apps` replaces an older app, and leaves an app newer than the pin in place unless `--force`. The dashboard flags an app only when it is older than the pin (or its `param.json` differs and the version cannot be read). It does not flag a newer app.

The inference gateway does not route by app version, so a mixed pool keeps working. One difference shows up in the app itself: before 0.11.0, codex against a Qwen model fails with "System message must be at the beginning". 0.11.0 folds those messages on the console. The update flag shows which consoles are behind. Fleet mode is not handled.

### PS5LM 0.13.0 inference access

The upstream API key is off by default. Enable it on the console under **Settings → Chat → API key**. PS5LM
stores that key in `settings.json` as `api_key` and can also accept keys from `LLAMA_API_KEY` in `env.txt`.
Direct clients to port 8081 must send `Authorization: Bearer <key>` when a key is required.

Companion learns the console key on demand after a `401` from a verified direct HTTP connection. It reads the
detected state root over FTP on that same console peer, preferring `settings.json` and falling back to the first
key in the comma-separated `LLAMA_API_KEY` list in `env.txt`. A normal keyless probe does not read either file
for authentication. The key stays in memory per console and is used only for direct requests to the verified
peer, never via a proxy or redirect. It is not shown in the dashboard or logged. Probes and the inference
self-test can refresh and retry once on `401`; the gateway does not replay a user's inference request.

PS5LM defaults to `LLAMA_ARG_CORS_ORIGINS=localhost` (same-origin browser access). Keyless requests must also
use a `Host` the console accepts, even from a CLI or the gateway: typically the console IP, a single-label name
such as `ps5`, or a local name such as `ps5.lan`. A public FQDN in the configured console host can get `403`
even if it resolves to a private IP. Use a local host name or IP in Companion. If the FQDN is required, enable
the upstream API key or explicitly allow the FQDN with an exact origin such as `http://ps5.example.com:8081`
in `LLAMA_ARG_CORS_ORIGINS` in the console's `env.txt`, then restart the app.

Browser clients using Companion's `/v1/...` must be on the Companion origin. Companion checks that boundary
before stripping `Origin` and `Sec-Fetch-*` headers on the server-to-server hop. The gateway preserves the
configured console `Host` and doesn't override PS5LM's host rules. It never forwards the client's credentials;
the console key and Companion's ingress authentication are separate. An anonymous Companion accepts inference
and self-test requests only on local hostnames, literal IPs, or explicitly allowed hosts. In `AllowedHosts`,
list exact hostnames or scoped patterns such as `*.example.com`, without ports. A match-all entry does not
allow public hostnames through this check, and browser requests must still match the Companion origin, including its port.

## Not automated

- Running the jailbreak itself, or getting Payload Manager and elfldr onto a console that has neither.
- Changing OnionHEN or ShadowMountPlus settings beyond the title allow-list and the bundled kstuff switch.
- Verifying the OnionHEN `config.ini` layout on a real console: the editor handles comma or semicolon separated values and warns
  on anything else.
