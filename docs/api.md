# REST API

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

## App and payload control

Payload launch needs [PS5 Payload Manager](https://github.com/itsPLK/ps5-payload-manager) on port 8084 and elfldr already listening on port 9021. Payload Manager cannot start elfldr itself.

App status and launch use the [VoidShell fork installed by setup](setup.md#voidshell-fork-build) on port 7007
(`GET /api/library`, `GET /api/stats`, `POST /api/launch`). Its stats include `running_app` and `firmware`.
The fork's legacy JSON `version` is frozen at `V1.1`; fork builds from `v1.1.1-nefarius.4` report the canonical
release as `semver`. The dependency status prefers `semver`, falling back to `version` when `semver` is absent.
Upstream-shaped stats are still accepted, and older fork builds keep working until `update` replaces them.

The port cannot be `0`. Routine probes use the configured host; network discovery is a separate action.
A truncated title ID of at least six characters is matched as a prefix (`PPSA9957` is PS5LM).
VoidShell v1.4.0 and later can wait up to 10 seconds for the title to start; older builds only queue the launch.
The app's own API on port 8081 becomes available once a model is loaded.

`POST /api/consoles/{consoleId}/apps/{ps5lm|ps5lmplus}/close` writes the `quit` file over FTP so the app exits
normally. It never force-kills the app. If the file has not been picked up after 20 seconds, the companion tries
to remove it at the original address. If cleanup cannot be confirmed, check the reported path on the original
console before relaunching. A changed DNS answer alone does not identify that console, so cleanup does not follow it.

Payload launch confirms the file was transferred, not that it is still running. Companion records Payload Manager
launches and probes VoidShell, ftpsrv, elfldr, and ps5-exporter directly. For kstuff-lite, etaHEN or OnionHEN, and
ShadowMountPlus, running checks match process names (`kstuff.elf`, `etahen.elf`, `onion_daemon.elf`, and
`shadowmountplus.elf`) from Payload Manager's `/processes_list`. A payload that patches the system and leaves no
process can't be detected this way.

The companion edits only [`auto_load` and `default_model`](auto-load.md) in `settings.json`; the apps' other
settings stay untouched.

## Model commands and transfers

Load and unload write the apps' command file and return `202`; the app picks it up within about a second and
restarts its llama-server. A second command while one is unconsumed returns `409`. If the file is never consumed,
the app is probably not running, which the companion cannot tell apart from "running without a model" while
port 8081 is closed.

Delete returns `200` after FTP no longer lists the file. A loaded or loading model, a pending command, or an active
transfer of that file returns `409`. A read-only location returns `400`. The PS5 app keeps its own model list until
it restarts or rescans. Projectors (`mmproj-*.gguf`) are separate files and are deleted one at a time. Details:
[docs/model-deletion.md](model-deletion.md).

Each console has its own transfer queue and runs one transfer at a time; different consoles transfer in parallel. A transfer: download to the cache (resumes after a dropped connection or restart), verify size and
SHA-256, upload as `name.gguf.part`, then rename. The apps never see a half-copied model.

Copying a model that is already on a console uses the same upload queue. The companion reads the file once from the source, checks its size and SHA-256, and uploads that copy to each selected console that does not already have the file name. The consoles do not have to be in an inference pool. A projector (`mmproj-*.gguf`) is copied only when it is selected; it is not added automatically with the main model. The read and a large upload on the same console take the FTP bulk lane one at a time, so status and model listings still use the other lane. Restarting the companion continues a copy that had not finished. The transfer list is stored as a versioned JSON object; an older file that is only a JSON array of transfers is still read.

For inference endpoints, see the [inference gateway reference](inference-gateway.md#routes).
