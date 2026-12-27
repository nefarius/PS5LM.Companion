# <img src="src/PS5LM.Companion.App/wwwroot/logo.png" align="left" alt="PS5LM Companion" width="64" height="64" />PS5LM Companion

[![Build status](https://github.com/nefarius/PS5LM.Companion/actions/workflows/ci.yml/badge.svg)](https://github.com/nefarius/PS5LM.Companion/actions/workflows/ci.yml)
[![GitHub Release](https://img.shields.io/github/v/release/nefarius/PS5LM.Companion?include_prereleases)](https://github.com/nefarius/PS5LM.Companion/releases/latest)
[![Docker Pulls](https://img.shields.io/docker/pulls/containinger/ps5lm-companion)](https://hub.docker.com/r/containinger/ps5lm-companion)
[![Docker Image Version](https://img.shields.io/docker/v/containinger/ps5lm-companion)](https://hub.docker.com/r/containinger/ps5lm-companion)
[![License: MIT](https://img.shields.io/github/license/nefarius/PS5LM.Companion)](LICENSE)
[![Discord](https://img.shields.io/discord/346756263763378176.svg)](https://discord.nefarius.at/)

Headless web dashboard that manages models and monitors a PS5 running PS5LM or PS5LM Plus, from any browser on your network.

[Project website](https://nefarius.github.io/PS5LM.Companion/) · [Website development and deployment](website/README.md)

> [!NOTE]
> Ahoy, traveler! 👋 This project has been "vibe-coded", meaning that the vast majority of the code has been written with the assistance of AI coding agents. I use my own work in production and value stability and security. Bear in mind, though, that the code you browse might not be an accurate reflection of my personal "style" or taste. The primary goal was to make a useful product, quickly, rather than focus on the development process itself. With that out of the way, if you find it useful, feel free to get inspired by it 😁

## Screenshots

<p align="center">
  <img src="assets/screenshots/overview.png" width="49%" alt="Overview: five consoles, all ready, with the loaded model">
  <img src="assets/screenshots/status-health.png" width="49%" alt="Status: the PS5LM app, its version, and the payload checks">
  <img src="assets/screenshots/status-telemetry.png" width="49%" alt="Status: generation, sensors and storage">
  <img src="assets/screenshots/models.png" width="49%" alt="Models: auto-load, the default model, and load, copy and delete">
  <img src="assets/screenshots/downloads.png" width="49%" alt="Downloads: Hugging Face fit guidance and completed transfers">
  <img src="assets/screenshots/inference.png" width="49%" alt="Inference: a pool and which consoles serve its alias">
  <img src="assets/screenshots/consoles.png" width="49%" alt="Manage consoles: the fleet, with test, edit and remove">
  <br><sub>Overview, Status, Models, Downloads, Inference and Manage consoles.</sub>
</p>

## About

PS5LM and PS5LM Plus only serve their API on port 8081 once a model is on disk and loaded, and their own UI is on the TV.
This companion runs on a PC, NAS or Raspberry Pi and talks to the console over the services those apps already rely on, so it
works before any model exists. It needs no changes to either app.

## Features

- Manages one or more consoles from one dashboard, each with its own status, models and transfer queue.
- Detects PS5LM (`PPSA99575`) and PS5LM Plus (`PPSA99581`) over FTP.
- Lifecycle-aware status: disconnected, app available without a model, loading, ready, generating.
- Lists models on the console; loads and unloads a model through the apps' command files, and deletes one GGUF at a time.
- Sets whether the app loads a model at launch, and which model (`auto_load` and `default_model` in `settings.json`). Every other setting is left as it is. The change applies the next time the app starts. See [docs/auto-load.md](docs/auto-load.md).
- Downloads GGUF models from Hugging Face on the companion and uploads them to the console. The Downloads page estimates whether a result fits the console; see [docs/downloads.md](docs/downloads.md).
- Optional inference gateway: one OpenAI/Anthropic-compatible endpoint that load-balances consoles running the same model.
- Checks whether PS5LM or PS5LM Plus is installed and running, and launches it, through the required [nefarius/voidshell](https://github.com/nefarius/voidshell) fork.
- Live telemetry from llama-server (port 8081) and ps5-exporter (port 9100) when they are available.
- Shows whether the required payloads are present. The pinned VoidShell fork is checked on its own port. Payload Manager's process list shows whether kstuff-lite, etaHEN (or onionHEN) and ShadowMountPlus are running. The companion records Payload Manager launches and checks ftpsrv, elfldr and ps5-exporter directly. It launches an installed payload through [PS5 Payload Manager](https://github.com/itsPLK/ps5-payload-manager).

## Support scope

- Companion: Linux, Windows or macOS with .NET 10, or the Docker image (linux/amd64, linux/arm64 via .NET base images).
- Console: jailbroken PS5 running PS5LM or PS5LM Plus with [ftpsrv](https://github.com/ps5-payload-dev/ftpsrv) on port 2121.
- Payload launch needs [PS5 Payload Manager](https://github.com/itsPLK/ps5-payload-manager) on port 8084 and elfldr already listening on port 9021. Payload Manager cannot start elfldr itself.
- App check and launch require the pinned [nefarius/voidshell](https://github.com/nefarius/voidshell) fork on port 7007 (`/api/library`, `/api/stats`, `POST /api/launch`). `setup` installs `v1.4.2`. That fork reports `running_app`, `firmware` and `semver` on `/api/stats`. Its JSON `version` stays frozen at `V1.1` for compatibility. From `v1.1.1-nefarius.4` on it also reports the canonical SemVer as `semver` (shown in the dependency status; absent on upstream and older fork builds). The companion prefers `semver` and still accepts an upstream-shaped stats body. Older pinned fork builds keep working until `update` replaces them. A port of 0 is rejected. Probes use the configured console host only; nothing scans the network for these services. A truncated title ID of at least 6 characters is matched as a prefix (`PPSA9957` is PS5LM). VoidShell v1.4.0 and later can wait up to 10 seconds for the requested title to run. Older builds only queue it. The app listens on port 8081 only once a model is loaded. REST: `GET /api/consoles/{id}/apps`, `POST /api/consoles/{id}/apps/{ps5lm|ps5lmplus}/launch` and `.../close`. Close writes the `quit` command file the apps poll (over FTP) so they exit through the system's exit path; it is never a kill. After 20 seconds without pickup, the companion tries to remove the file at the original address. If cleanup cannot be confirmed, check the reported path on the original console before relaunching. A changed DNS answer alone cannot identify that console, so cleanup does not follow it.
- Not supported: force-killing the PS5LM app, or detecting a payload that patches the system and leaves no process. Running checks match process names (for example `kstuff.elf`, `etahen.elf`, `onion_daemon.elf`, `shadowmountplus.elf`) from Payload Manager's `/processes_list`. The companion edits only `auto_load` and `default_model` in `settings.json`; the apps' other settings stay untouched.

## Quick start

The published image is [`containinger/ps5lm-companion`](https://hub.docker.com/r/containinger/ps5lm-companion). `:latest` follows stable releases. Pin a version (`containinger/ps5lm-companion:1.8.1`) to stay on one. Prereleases are published as their own tags and leave `:latest` where it is.

```sh
docker run -d --pull always -p 8080:8080 -v ps5lm-companion:/data \
  -e PS5__Consoles__ps5__Host=192.168.1.50 \
  -e Companion__AccessToken=unique-secret \
  containinger/ps5lm-companion
```

Replace `unique-secret` with a unique secret before publishing port 8080. The command under [Building from source](#building-from-source) uses the same placeholder.

### Building from source

Prerequisite: Docker Engine or the Docker CLI (`docker build` and `docker run`), and the [.NET SDK 10.0.100 or newer](#build) (`global.json`).

```sh
dotnet tool restore
version=$(dotnet minver --tag-prefix v)
docker build -f docker/Dockerfile \
  --build-arg MINVERVERSIONOVERRIDE="$version" \
  -t ps5lm-companion .
docker run -p 8080:8080 -v ps5lm-companion:/data \
  -e PS5__Consoles__ps5__Host=192.168.1.50 \
  -e Companion__AccessToken=unique-secret \
  ps5lm-companion
```

The image build excludes `.git`, so MinVer cannot calculate a version inside Docker. `MINVERVERSIONOVERRIDE` is required. The command above uses the pinned MinVer CLI, which produces the same version as `dotnet build`.

A locally tagged `ps5lm-companion` image is a separate repository from `containinger/ps5lm-companion`. A command that names `ps5lm-companion` runs that local tag, which stays at the commit it was built from.

## Configuration

Configuration (environment variables use `__` for nesting). Each console is a section `PS5:Consoles:{id}` where `{id}`
is a stable slug (lowercase letters, digits and hyphens, at most 40 characters); it appears in API routes and keys the
download cache, so do not rename it casually. Consoles can also be added in the dashboard under Manage consoles.
Entries from configuration stay read-only and are marked "from configuration". Consoles added in the dashboard are
stored in `data/consoles.json` and apply without a restart. A stored console whose id is also in configuration is ignored. A stored entry that fails validation (a host the current rules reject, say) is skipped with a warning naming it, and stays untouched in the file when other consoles are saved; fix or remove it by hand.

| Key | Default | Purpose |
|---|---|---|
| `PS5:Consoles:{id}:Host` | required | Console IP or host name |
| `PS5:Consoles:{id}:DisplayName` | the id | Name shown in the dashboard |
| `PS5:Consoles:{id}:Description` | none | Optional purpose, at most 120 characters, shown under the name in the navigation menu |
| `PS5:Consoles:{id}:Location` | none | Optional place, at most 80 characters, shown on that console's status page |
| `PS5:Consoles:{id}:FtpPort` / `LlamaPort` / `ExporterPort` | 2121 / 8081 / 9100 | Service ports |
| `PS5:Consoles:{id}:VoidShellPort` | 7007 | Required port of the pinned nefarius VoidShell fork (not the companion's own port 8080). 1–65535; 0 is rejected. A stored console with port 0 is skipped at startup |
| `PS5:Consoles:{id}:ElfldrPort` | 9021 | elfldr, required before Payload Manager can launch anything |
| `PS5:Consoles:{id}:PayloadManagerUrl` | `http://{Host}:8084` | Payload Manager base URL when it is not on port 8084 of the console |
| `PS5:Consoles:{id}:Variant` | auto | `PS5LM` or `PS5LMPlus`; required when both apps are installed |
| `PS5:Consoles:{id}:PollIntervalSeconds` | 3 | Status refresh interval in seconds. HTTP probes keep their connections between refreshes |
| `PS5:DnsCacheSeconds` | 300 | How long a console host lookup is reused, in seconds. `0` resolves on every connection. Lookups ask for IPv4 first and try IPv6 only when the name has no IPv4 address. A saved edit retires cached answers and HTTP pools only for hosts no other console uses. Shared names follow normal expiry. Connection tests use fresh lookups without changing live answers. Web setup and update jobs keep their own answers for the duration of the job. |
| `PS5:Consoles:{id}:DiscoveryCacheSeconds` / `LoadGraceSeconds` | 30 / 600 | How long an app installation lookup is reused; how long the status stays "loading" after a load request while port 8081 is closed |
| `PS5:Consoles:{id}:UpdateCheckIntervalMinutes` | 360 | Background hash check for pinned payloads; `0` disables scheduled checks (the status page can still run one) |
| `Companion:AccessToken` | none | Shared secret for the dashboard and `/api` (bearer token or login cookie) |
| `Companion:AllowAnonymous` | false | Allow a network listener without a token (trusted networks only). A blank `Companion:AccessToken` is rejected at startup, never read as anonymous |
| `Companion:DataDirectory` | `data` | Download cache, transfer list and `consoles.json` (`/data` in the Docker image; mount a volume) |
| `HuggingFace:Token` | none | Access token, only for gated or private repositories |
| `HuggingFace:BaseUrl` | `https://huggingface.co` | Hub API and download base URL |
| `HuggingFace:DefaultBudgetGib` | 11.38 | GiB assumed free when `app.log` has no GPU memory line. The fit check uses that line when the app wrote one; see [docs/downloads.md](docs/downloads.md) |
| `Inference:Pools:{alias}:Model` / `Consoles:{n}` | none | Opt-in [inference gateway](#inference-gateway): the model and the consoles that serve it |
| `Inference:Pools:{alias}:AlternateNames:{n}` | none | Extra `model` names (exact, or a prefix ending in `*`) that reach the pool |
| `Inference:MaxConcurrentPerConsole` / `MaxQueuedRequests` / `QueueTimeoutSeconds` | 1 / 16 / 30 | Requests per console at once; waiting requests across all pools; how long a request waits (see [Inference gateway](#inference-gateway)) |
| `Inference:UpstreamTimeoutSeconds` / `MaxRequestBodyMegabytes` | 900 / 32 | Silence timeout for a forwarded request; body size read to find the model |
| `Inference:AffinityMinutes` | 30 | How long a conversation keeps preferring the console that served it last (prompt cache reuse); 0 turns it off |

The companion refuses to start on a non-loopback address without `Companion:AccessToken`, unless
`Companion:AllowAnonymous` is set. The check covers `urls`/`ASPNETCORE_URLS`, `HTTP_PORTS`, `HTTPS_PORTS` and
`Kestrel:Endpoints`. The token travels in clear text over plain HTTP: put the companion behind a TLS reverse proxy
(the login cookie is marked `Secure` on HTTPS) unless the network is trusted.

## Setting up a fresh console

`setup` is a one-shot command for a console that only runs [PS5 Payload Manager](https://github.com/itsPLK/ps5-payload-manager) on
port 8084. It does not start the dashboard. It upgrades Payload Manager if needed, uploads the payloads (elfldr, kstuff-lite,
ftpsrv, VoidShell with its `index.html`, OnionHEN, ShadowMountPlus, PS5 Web File Manager), enables autoload with a pause between
every payload, launches them, switches off OnionHEN's bundled kstuff when the stored build still loads one, installs PS5LM or PS5LM Plus for ShadowMountPlus,
and prints a report. Downloads
come from a pinned manifest with SHA-256 checksums. Details: [docs/setup.md](docs/setup.md).

```sh
dotnet PS5LM.Companion.App.dll setup --host 192.168.1.50 --variant ps5lmplus
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  setup --host 192.168.1.50 --variant ps5lm --upgrade-payload-manager
```

`-it` keeps the coloured report. `--pull always` fetches the current `:latest` before the command runs, so the pins in the image match the current release. The `dotnet` line is for a build from source.

Setup installs the required [nefarius/voidshell fork](docs/setup.md#voidshell-fork-build) because upstream v1.1.1 does not start on some firmware (e.g. 13.40). The companion expects that build on port 7007 afterwards. Setup fails if it does not come up.

The manifest pins OnionHEN v1.0.0-beta10, ShadowMountPlus 1.7beta13b (tag `1.17beta13b`), and PS5 Web File Manager v1.18.
See [payload pin changes](docs/update.md#payload-pin-changes) for the 120 Hz allowlist, known Rest Mode issue,
ShadowMountPlus configuration and permissions, and Web File Manager readiness limits.

Exit code 0: nothing failed. 2: a component is not working. 1: bad arguments or manifest.

## Updating a console

`update` compares the console with the pins baked into the image and replaces only what differs. A plain `setup` rerun skips payloads that are already stored, so an older VoidShell (or any other pinned payload) stays in place until `update` replaces it. It also keeps an installed PS5LM app that differs from the pin. `update --apps` upgrades an older app and leaves a newer one in place unless `--force`. Details: [docs/update.md](docs/update.md).

```sh
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  update --host 192.168.1.50 --check
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  update --host 192.168.1.50 --restart
```

`--check` reports what is out of date and changes nothing. `--restart` stops a running VoidShell and launches the uploaded build, replaces a running `ftpsrv` on port 2121, and relaunches ShadowMountPlus so the new copy replaces the running one when VoidShell confirms no title is running. Add `--apps` to update an installed PS5LM or PS5LM Plus app, `--restart-apps` with `--apps` to close a running app before that update and launch it again afterwards, and `--variant ps5lm` or `--variant ps5lmplus` to limit that to one title. `--settings` rewrites the autoload order, pauses, countdown and OnionHEN bundled-kstuff switch (v0.9.x only; v1.x does not bundle kstuff); repeat `--host` or pass `--all-consoles` to do that for a fleet. The new boot configuration takes effect at the next boot. OnionHEN v1.0.0-beta10, like beta9, needs kstuff-lite in that list before it.

## Dashboard

Open `http://<companion>:8080/`. The dashboard is Blazor Server with MudBlazor and updates live over its circuit; it
needs no extra configuration. The overview lists every console; with one console, `/` opens that console. Each console has its own pages under `/consoles/{id}`
(status, models, downloads); the address is the selection, so a link opens that console. The drawer lists the same
pages, and the top bar names the console the page shows. Every console keeps being polled in the background.

- **Status** (`/consoles/{id}`): lifecycle, loaded model, generation speed, sensors, drive space, and the payload dependencies. Launch sends an installed payload through Payload Manager. The result confirms the file was transferred. Whether kstuff-lite, etaHEN and ShadowMountPlus are running comes from the process list.
- **Models** (`/consoles/{id}/models`): models on the console with Load, Unload, Delete and Copy. Delete removes the selected file; see [Deleting models](docs/model-deletion.md). Copy reads selected files from this console and queues them onto other consoles; see [Copying models](docs/downloads.md#copying-a-model-to-other-consoles).
- **Downloads** (`/consoles/{id}/downloads`): search Hugging Face, see whether a repository and each file are likely to fit, queue a file, watch download and upload progress, cancel. A copy from another console appears here too. See [Whether a model fits](docs/downloads.md).
- **Inference** (`/inference`): add, edit, rename and delete pools, see which consoles can serve each, run the self-test and benchmark, and download a pool's model to consoles that lack it.
- **Manage consoles** (`/settings/consoles`): add, edit, rename and remove consoles, scan the local network for them, and test settings before saving. The same test, edit and delete actions are on each console in the drawer; delete asks for confirmation and is refused while a transfer or copy is still running. A scan confirms over FTP, and through VoidShell on port 7007 when FTP is closed or the login fails (including a console that has neither app installed yet). When reverse DNS yields a name that points back at the address, that name is offered and the address can still be chosen.

With `Companion:AccessToken` set, the browser is sent to `/login` once and keeps an HttpOnly cookie that holds a data-protected, 30-day session proof, not the token itself (`POST /logout` clears it). Behind a TLS-terminating proxy on the same host, `X-Forwarded-Proto` is honoured so the cookie gets `Secure`; proxies on other addresses are not trusted unless you configure them (for example `ASPNETCORE_FORWARDEDHEADERS_ENABLED`).

## REST API

All routes live under `/api` and need the token when one is configured (`Authorization: Bearer <token>`).

Console-scoped routes live under `/api/consoles/{consoleId}`; an unknown id returns `404`.

| Route | Purpose |
|---|---|
| `GET /api/consoles` | Configured consoles with their lifecycle and whether each came from configuration or was added in the companion |
| `POST /api/consoles` | Add a console. An id that already exists returns `409` |
| `POST /api/consoles/test` | Check unsaved settings: FTP and the installed app, Payload Manager, elfldr, the required VoidShell fork, ps5-exporter, and llama-server (a closed llama port is not a failure). A VoidShell port of 0 is rejected |
| `POST /api/consoles/discover` | Scan the local IPv4 networks, or `{ "cidr": "192.168.1.0/24" }`, for consoles. A prefix wider than /22 is capped. FTP confirms a console; VoidShell on port 7007 does when FTP is closed or the login fails. `hostName` is set when that name resolves back to the address |
| `GET /api/consoles/{consoleId}/settings` | That console's settings and whether they came from configuration |
| `PUT /api/consoles/{consoleId}` | Replace a user console's settings. An optional `id` renames it, and the response then includes `Location: /api/consoles/{newId}`. A configuration console, an id that already exists, a queued or running transfer, or a configuration pool that still lists the console returns `409` |
| `DELETE /api/consoles/{consoleId}` | Remove a user console. A configuration console, or one with a queued or running transfer, returns `409` |
| `GET /api/consoles/{consoleId}/status` | Normalised console status, including payload dependencies |
| `GET /api/consoles/{consoleId}/dependencies` | Payload installation and health from the latest status check |
| `POST /api/consoles/{consoleId}/dependencies/{id}/launch` | Launch an installed payload by its stable id (`kstuff-lite`, `etahen`, `shadowmountplus`, `ftpsrv`) |
| `POST /api/consoles/{consoleId}/payload-manager/restart` | Restart Payload Manager through the pinned recovery flow |
| `GET /api/consoles/{consoleId}/updates` | Pinned-vs-installed component drift for the status page |
| `POST /api/consoles/{consoleId}/updates/check` | Re-run the drift check now |
| `POST /api/consoles/{consoleId}/boot-settings/apply` | Rewrite autoload order, pauses, countdown and OnionHEN bundled-kstuff switch to the pin |
| `GET /api/consoles/{consoleId}/app-settings/auto-load` | Read `auto_load` and `default_model` from the app's `settings.json` |
| `PUT /api/consoles/{consoleId}/app-settings/auto-load` | Replace only `auto_load` and `default_model` in `settings.json` |
| `GET /api/consoles/{consoleId}/apps` | Whether PS5LM and PS5LM Plus are installed. The required VoidShell fork reports which one is running |
| `POST /api/consoles/{consoleId}/apps/{ps5lm\|ps5lmplus}/launch` | Launch returns `200` for a confirmed start or an already-running title, `202` for a legacy queued request, `409` for a concurrent launch and `503` on failure or timeout. Check status before retrying a timeout. `.../close` writes the shared `quit` file only after a fresh, direct VoidShell check on the FTP console confirms the requested app is running |
| `GET /api/consoles/{consoleId}/models` | Models on the console and the storage locations that accept uploads |
| `POST /api/consoles/{consoleId}/models/load` | `{ "path": "<appPath from models>" }`; only known model paths are accepted |
| `POST /api/consoles/{consoleId}/models/unload` | Unload the current model |
| `DELETE /api/consoles/{consoleId}/models` | `{ "path": "<appPath from models>" }`; deletes that one file |
| `POST /api/consoles/{consoleId}/model-copies` | Copy files already on this console. `{ "paths": ["<appPath>"], "targets": [{ "consoleId", "targetRoot"? }] }`. `202` when a new upload was queued, `200` when every pair was already present or already queued. `400` when the selection is empty, a destination is the source, or two files would write the same name. `404` when the console or a path is unknown. `503` when the source cannot be listed |
| `GET /api/model-copies/{batchId}` | That copy: each file, and the outcome on each destination |
| `DELETE /api/model-copies/{batchId}` | Cancel the source read and unfinished uploads. A file already renamed into place is left there |
| `GET /api/consoles/{consoleId}/transfers` | List that console's transfers |
| `POST /api/consoles/{consoleId}/transfers` | Queue `{ "repo", "fileName", "targetRoot"? }` for that console |
| `DELETE /api/consoles/{consoleId}/transfers/{id}` | Cancel a transfer (`404` if it belongs to another console) |
| `GET /api/hub/search?q=` | Search Hugging Face for GGUF repositories (shared) |
| `GET /api/hub/files?repo=owner/name` | List a repository's `.gguf` files (shared) |

Load and unload write the apps' command file and return `202`; the app picks it up within about a second and
restarts its llama-server. A second command while one is unconsumed returns `409`. If the file is never consumed,
the app is probably not running, which the companion cannot tell apart from "running without a model" while
port 8081 is closed.

Delete returns `200` after FTP no longer lists the file. A loaded or loading model, a pending command, or an active
transfer of that file returns `409`. A read-only location returns `400`. The PS5 app keeps its own model list until
it restarts or rescans. Projectors (`mmproj-*.gguf`) are separate files and are deleted one at a time. Details:
[docs/model-deletion.md](docs/model-deletion.md).

Each console has its own transfer queue and runs one transfer at a time; different consoles transfer in parallel. A transfer: download to the cache (resumes after a dropped connection or restart), verify size and
SHA-256, upload as `name.gguf.part`, then rename. The apps never see a half-copied model.

Copying a model that is already on a console uses the same upload queue. The companion reads the file once from the source, checks its size and SHA-256, and uploads that copy to each selected console that does not already have the file name. The consoles do not have to be in an inference pool. A projector (`mmproj-*.gguf`) is copied only when it is selected; it is not added automatically with the main model. The read and a large upload on the same console take the FTP bulk lane one at a time, so status and model listings still use the other lane. Restarting the companion continues a copy that had not finished. The transfer list is stored as a versioned JSON object; an older file that is only a JSON array of transfers is still read.

## Inference gateway

Opt-in. The companion can serve the OpenAI, Anthropic and System One APIs on its own port and spread requests over
consoles that run the same model, so clients get one base URL (`http://<companion>:8080/v1`). It is off until a
pool exists. A pool added in the dashboard starts serving without a restart. Forwarding uses [YARP](https://github.com/dotnet/yarp) and streams request and response bodies.

Forwarding and Self Test connect directly to the observed IP and preserve the configured HTTP `Host`.
If a proxy hides the server address, allow the companion to read `/metrics` and `/v1/models` directly too.
If it cannot confirm the same model on the direct connection, the gateway returns 503 and Self Test skips
the console without sending the prompt.

Each public alias (the `model` clients send) names a loaded model and the consoles allowed to serve it:

```sh
-e Inference__Pools__qwen__Model=Qwen3-8B-Q4_K_M.gguf \
-e Inference__Pools__qwen__Consoles__0=living-room \
-e Inference__Pools__qwen__Consoles__1=den
```

PS5LM answers with whatever model is loaded and ignores the `model` field, so the gateway checks instead. A console is a
candidate for an alias only while its lifecycle is `Ready` or `Generating` and the model it reports as loaded matches
`Model`: a bare file name matches that file in any folder, a full path (as in `GET /v1/models` on the console) matches
exactly. A console that is loading, unloaded or has another model is never sent that alias's requests.

**Alternate model names.** Clients that hard-code their own model names (Claude Code sends `claude-*` names) can still
reach a pool: list them under `AlternateNames` (or in the pool editor). An entry is an exact name or a prefix ending in `*`
(`*` alone catches everything else). A request's `model` is matched, ignoring case, first against aliases, then exact
names, then the longest prefix. The same name or prefix cannot belong to two pools. `GET /v1/models` lists only aliases,
and the `X-PS5LM-Pool` response header names the pool that answered.

```sh
-e Inference__Pools__qwen__AlternateNames__0=claude-*
```

| Route | Behaviour |
|---|---|
| `POST /v1/chat/completions`, `/v1/completions`, `/v1/responses`, `/v1/messages`, `/v1/systemone` | Forwarded to one console; JSON and server-sent events are streamed |
| `POST /v1/chat/completions/input_tokens`, `/v1/responses/input_tokens`, `/v1/messages/count_tokens` | Forwarded the same way |
| `GET /v1/models` | The configured aliases with `replicas` and `ready` counts; not forwarded |
| `GET /api/inference/pools` | Per alias and console: lifecycle, loaded model, active requests, and why a console is excluded |
| `POST /api/inference/pools` | Add a pool (`alias`, `model`, `consoles`). A configuration alias returns `409` |
| `PUT /api/inference/pools/{alias}` | Replace a user pool; an optional `alias` in the body renames it. A configuration pool or an existing target alias returns `409` |
| `DELETE /api/inference/pools/{alias}` | Remove a user pool. A request already admitted finishes |
| `GET /api/inference/pools/{alias}/models` | Every model file found on the pool's consoles (projector files named `mmproj*` are left out) and which consoles have it |
| `POST /api/inference/pools/{alias}/test`, `/benchmark`; `GET .../results` | Self-test, benchmark and their latest results (see below) |
| `POST /api/inference/pools/{alias}/sync` | Queue the pool model's download on every pool console that lacks it (see below). `409` when no console has the model or its source is unknown |

Not forwarded: `/props`, `/slots`, `/lora-adapters`, `/metrics`, `/models/*`, the web UI, `/v1/embeddings` and
`/v1/chat/completions/control` (control needs the console that runs the stream). `GET /health` stays the process
check; use `/api/inference/pools` to see whether any console can answer.

Behaviour:

- The gateway reads the top-level `model` of the JSON body to pick the pool, then forwards the original body. A request
  without `model` uses the only pool; with several pools it gets `400`. An unknown alias gets `404`.
- Among ready consoles with a free slot it picks the least busy one, idle before generating, then the least recently used.
  `Inference:MaxConcurrentPerConsole` (default 1, PS5LM starts llama-server with one slot) bounds requests per console.
- **Conversation affinity:** a console runs one slot with no RAM prompt cache, so a turn that lands on another console re-processes
  the whole prompt. Requests of one conversation therefore return to the console that served it last while it has a free slot,
  else they move to another console at once (a long wait would cost more than a cache miss). The conversation is identified by
  the `X-PS5LM-Session` request header, else `prompt_cache_key`, else `metadata.user_id`, else a hash of the system prompt and
  first user message. `X-PS5LM-Affinity` in the response is `new`, `hit` or `moved`; it is absent without a conversation.
  `Inference:AffinityMinutes` (30; 0 turns it off) is how long a conversation is remembered. A console status that was read
  before the gateway released it no longer counts as "generating", so it is not passed over for the other console.
- When every console is busy a request waits, up to `Inference:MaxQueuedRequests` (16) at once and
  `Inference:QueueTimeoutSeconds` (30); beyond that it gets `429`, and when no console serves the alias or the wait ends, `503`
  with `Retry-After`. A generation can take minutes, so a second concurrent agent session may need a larger
  `QueueTimeoutSeconds` (for example 600) to wait instead of failing.
- A request is never retried on another console: once forwarding starts, a failure returns `502` and the client decides.
  Closing the client connection cancels the request on the console and frees its slot.
- `Inference:UpstreamTimeoutSeconds` (900) cancels a request that is silent in both directions; prompt evaluation on a
  console can take minutes. `Inference:MaxRequestBodyMegabytes` (32) caps what is read to find the model.
- The companion's access token is accepted as `Authorization: Bearer` or `x-api-key` and is removed before forwarding.
  Errors under `/v1` are JSON in the OpenAI shape (`/v1/messages`: the Anthropic shape). Responses carry `X-PS5LM-Console`.
- **Self-test:** the **Inference** dashboard page and `POST /api/inference/pools/{alias}/test` send a tiny non-streaming request
  (`max_tokens` 8) to every ready console of the pool and report pass, fail or skipped with timings.
  `POST /api/inference/pools/{alias}/benchmark` streams a fixed prompt (`max_tokens` 64) and reports first-byte and
  first-token time, prompt and generation tokens per second (the console's own `timings` when it sends them) and token counts.
  `GET /api/inference/pools/{alias}/results` returns the latest of each since the companion started. Runs wait behind
  live requests for the console's slot, run one at a time per alias (`409` otherwise), and are not kept across restarts.
  They test each console directly; they do not send traffic through the load balancer. They also overwrite the console's single
  prompt cache, so the next agent turn there re-processes its whole prompt: avoid running them mid-session.
- In one measured setup, slow first replies came from prompt processing on the console, not the gateway; see [docs/app-arguments.md](docs/app-arguments.md).
- Pools from configuration stay read-only. Pools added in the dashboard are stored in `data/inference-pools.json` and apply without a restart. Each alias needs consoles loaded with the same model; this does not load models.
- **Download to missing consoles:** the button on each pool card (and `POST /api/inference/pools/{alias}/sync`) finds a pool console
  that has the model and learns where it came from: first the finished entries of PS5LM's `downloads.json` in its state folder
  (the PS5LM in-app download list; renamed copies are skipped), then the companion's own completed transfers. It then queues the
  same Hugging Face download on each pool console that lacks the file; progress shows on that console's Downloads page.

Known limitations (edge cases around editing consoles and pools while requests are in flight):

- Console and pool edits are delivered to the router in commit order, and a renamed or replaced console takes over its
  predecessor's request count before it can be chosen, and a console removed and added again under the same id inherits the requests still streaming from the removed one until they end. A conversation's console and pool are tracked by identity, and the
  most recent assignment wins when a pool is renamed. These guard the common races but not every interleaving of a
  console edit with a pool edit made by another operator at the same instant; the effect is at worst one request on a
  console without the conversation's prompt cache, or one over-admission that ends when its lease is released.
- A pool saved in `data/inference-pools.json` that references a console which is not registered at startup is withheld
  until that console exists. Removing a member console updates the pools the gateway holds, but a withheld entry is only
  rewritten by the next pool edit, and if saving the pool file fails after a console removal the stored pool still names
  the removed console until the next successful pool save. Re-save the pool in the dashboard to repair it.
- Removing a console that was just renamed or replaced runs after the replacement already exists. A removal that arrives
  late (a delayed or retried request) can still take the replacement's pool membership with it, and delete a pool whose
  only member it was. Re-add the console and re-create the pool if that happens.
- A pool sync that is running when its target console is replaced finishes against the console it started with, not the
  replacement. The next sync of that pool uses the replacement.
- A stored console that fails to load (a setting of the wrong type, say) stays untouched in the console file, and other consoles keep loading and saving beside it. An older build that reads the whole file at once rejects such a mixed file and loads no stored consoles, so before rolling back, fix or remove the entry the logs report as kept.
- A rejected entry in `consoles.json` that you repair by hand while Companion is running can be overwritten by the next save from the in-memory list. Stop Companion, repair the file, then start it again.
- If the current `consoles.json` cannot be read during a save, malformed entries that would have been retained may be dropped when the file is replaced.
- The health probe reads `PREFERHOSTINGURLS` only from `ASPNETCORE_PREFERHOSTINGURLS` (and the other sources it documents), not from every effective configuration source, so it may probe a different listener than the host selects. A listener whose DNS name resolves to another host inside a container can also be mistaken for local health.
- A stored console entry with both `id` and `Id` keys is matched by its first exact-case `id`, not by the deserializer's last-wins rule, so saving a console with that id may replace or keep the wrong malformed entry.
- A pool alias of exactly 100 characters before the wildcard is accepted now but rejected by older builds on rollback, which withhold that pool.
- A pool sync that overlaps a console rename can report a download as queued after the rename removed its queue.

## Planned MCP agent runtime

The [MCP agent runtime implementation plan](docs/mcp-agent-runtime-plan.md) describes
delegating coding tasks from Cursor, Codex, and ChatGPT to the inference cluster.
It covers isolated execution workers, durable jobs, shared inference admission,
patch handoff, and NuGet integration choices for this stack. This is a design
proposal; the agent runtime is not implemented.

## Build

Prerequisite: .NET SDK 10.0.100 or newer (`global.json`).

```sh
dotnet restore PS5LM.Companion.slnx
dotnet build PS5LM.Companion.slnx -c Release
dotnet test PS5LM.Companion.slnx -c Release
```

## Support policy

The issue tracker is not a help desk. Include the companion version and logs when reporting a bug.

## Licence

MIT, see [LICENSE](LICENSE). Not affiliated with Sony Interactive Entertainment. "PlayStation" and "PS5" are trademarks of
Sony Interactive Entertainment.

## Sources & 3rd party credits

### Related

- [PS5LM](https://github.com/cobanov/PS5LM)
- [PS5LM Plus](https://github.com/abhi245y/PS5LM-Plus)

### Console services

- [nefarius/voidshell](https://github.com/nefarius/voidshell), the required fork of [amilarajans/voidshell](https://github.com/amilarajans/voidshell)
- [PS5 Payload Manager](https://github.com/itsPLK/ps5-payload-manager)
- [ps5-payload-dev](https://github.com/ps5-payload-dev): [ftpsrv](https://github.com/ps5-payload-dev/ftpsrv) and [elfldr](https://github.com/ps5-payload-dev/elfldr)
- [nefarius/ftpsrv](https://github.com/nefarius/ftpsrv), the pinned fork of ftpsrv with BFS-accelerated internal SSD uploads from [ftpsrv#34](https://github.com/ps5-payload-dev/ftpsrv/pull/34) (see [docs/setup.md](docs/setup.md#ftpsrv-fork-build))
- [kstuff-lite](https://github.com/EchoStretch/kstuff-lite)
- [OnionHEN](https://github.com/aydencharles/onionHEN)
- [ShadowMountPlus](https://github.com/drakmor/ShadowMountPlus)
- [PS5 Web File Manager](https://github.com/owendswang/ps5-web-file-manager)
- [ps5-exporter](https://github.com/Marice/ps5-exporter)

### Dependencies

Shipped NuGet packages. The dashboard About page lists the same set.

- [FastEndpoints](https://github.com/FastEndpoints/FastEndpoints) (MIT)
- [FluentFTP](https://github.com/robinrodricks/FluentFTP) (MIT)
- [Microsoft.Extensions.Http](https://github.com/dotnet/runtime) and [Microsoft.Extensions.Options.DataAnnotations](https://github.com/dotnet/runtime) (MIT)
- [Microsoft.Extensions.Http.Resilience](https://github.com/dotnet/extensions) (MIT)
- [MinVer](https://github.com/adamralph/minver) (Apache-2.0, build-time)
- [MudBlazor](https://github.com/MudBlazor/MudBlazor) (MIT)
- [Refit](https://github.com/reactiveui/refit) and [Refit.HttpClientFactory](https://github.com/reactiveui/refit) (MIT)
- [Serilog.AspNetCore](https://github.com/serilog/serilog-aspnetcore) (Apache-2.0)
- [Serilog.Sinks.Console](https://github.com/serilog/serilog-sinks-console) (Apache-2.0)
- [Serilog.Sinks.File](https://github.com/serilog/serilog-sinks-file) (Apache-2.0)
- [Spectre.Console](https://github.com/spectreconsole/spectre.console) (MIT, CLI reports via Spectre.Console.Cli)
- [YARP](https://github.com/dotnet/yarp) (MIT, inference gateway forwarding)
