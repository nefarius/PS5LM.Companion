# Real-console verification

The automated tests use fakes for the console and, for `FtpFileSystem`, a real FTP server (FubarDev.FtpServer).
They cannot prove behaviour against ftpsrv, ps5-exporter or the apps themselves. Run the automated live-console
smoke suite and this checklist against a console before a release, for each of PS5LM and PS5LM Plus, and note the
app and ftpsrv versions tested.

## Automated live-console smoke suite

`tests/PS5LM.Companion.Tests/Live/LiveConsoleSmokeTests.cs` exercises the real `PayloadManagerAdminClient`,
`VoidShellClient`, `FtpFileSystem`, `PayloadManagerRestartService`, and `UpdateRunner` against a jailbroken console on
your LAN. These tests are skipped in CI and normal `dotnet test` runs unless `PS5_LIVE_HOST` is set.

Read-only checks (safe against any running console; explicitly pins `PS5_LIVE_ALLOW_MUTATIONS=0` so an inherited shell
variable cannot authorize writes or restarts):

```bash
PS5_LIVE_HOST=ps5-albedo.lan PS5_LIVE_ALLOW_MUTATIONS=0 dotnet test --filter Category=LiveConsole
```

Full pre-release suite including mutating checks (FTP upload/rename/delete round-trip, `/manage:upload?...&mode=replace`
re-upload of an existing `ps5-web-file-manager.elf` slot, live Payload Manager restart asserting startup autoload is
aborted without duplicating `kstuff.elf`, and live `ftpsrv` self-replace PID handoff):

```bash
PS5_LIVE_HOST=ps5-albedo.lan PS5_LIVE_ALLOW_MUTATIONS=1 dotnet test --filter Category=LiveConsole
```

Maintenance prerequisite and recovery for mutating runs:
- Run mutating tests only against an idle, prepared console with no concurrent Companion transfers, inference workloads,
  or other test runners targeting the same host.
- If a mutating run fails or is cancelled mid-test, recover and verify the same endpoints used by the run before
  resuming normal workloads:
  - If Payload Manager stayed stopped, recover it with the companion's **Restart Payload Manager** action (which
    aborts startup autoload automatically so it does not launch a second `kstuff.elf`). If you must relaunch it
    manually via `elfldr`, immediately send `POST /abort` with header `X-PLDMGR-Request: 1` (required by Payload
    Manager 0.6.x for mutating requests, ignored by 0.5.x) before the autoload countdown expires and confirm a 2xx
    response. After relaunch, verify `/autoload_status` is idle or aborted with `done: 0` and `/processes_list` reports
    exactly one `kstuff.elf`.
  - If FTP stayed down, or a `ftpsrv` self-replace handoff was interrupted while port 2121 still answers (the old
    listener can remain up until the incoming fork finishes), reconcile the `ftpsrv.elf` PID handoff on
    `/processes_list` and confirm a fresh FTP operation (for example `LIST` or a small `STOR`) before resuming transfers.
    To relaunch `ftpsrv.elf` from Payload Manager manually, look up its `slot` (or `path` on 0.5.x) from
    `GET /list_payloads`, send `POST /loadpayload:<target>` with header `X-PLDMGR-Request: 1`, confirm a 2xx response,
    and verify `ftpsrv.elf` appears on `/processes_list` and answers a fresh FTP listing. Alternatively, run
    `dotnet run --project src/PS5LM.Companion.App -- update --host <host> --restart` (passing `--payload-manager-url`
    and `--ftp-port` when non-default ports are configured; note that `update` also updates any other stale manifest
    payloads).
  - The `mode=replace` upload check overwrites the existing `ps5-web-file-manager.elf` slot. Run it only on a disposable
    lab console or when that slot already matches the pinned manifest hash. If the test fails or is cancelled after the
    upload but before hash readback, restore or re-verify that slot (for example `update --check` / `update` for that
    payload) before returning the console to normal use.

Optional port overrides: `PS5_LIVE_FTP_PORT` (default `2121`), `PS5_LIVE_PM_PORT` (default `8084`),
`PS5_LIVE_VOIDSHELL_PORT` (default `7007`), and `PS5_LIVE_ELFLDR_PORT` (default `9021`).

## Assumptions taken from the apps' behaviour

- ftpsrv listens on 2121, accepts any login and answers Unix-style `LIST`.
- Each app polls `{stateRoot}/load` and `{stateRoot}/unload` about once a second, reads the first line, deletes the
  file and restarts itself. An empty `unload` file is ignored, so the companion writes `-`.
  Companion writes `load`, `unload`, and `quit` to temporary siblings and renames them into place so the polls
  only see complete commands.
- State root: `/data/PS5LM` for both apps when the HEN opens `/data`. When it does not, PS5LM Plus uses
  `/mnt/sandbox/PPSA99581_000/download0/PS5LM`, and PS5LM 0.11.0 or newer uses `/mnt/sandbox/PPSA99575_000/download0/PS5LM`.
  The app sees either as `/download0/PS5LM`. PS5LM 0.9.1 and 0.10.0 only use `/data/PS5LM`.
- PS5LM 0.12.0 (`contentVersion` `01.012.000`) uses the same command files, port 8081 and state roots as 0.11.0.
  Hub Fit may plan `q8_0/q4_0` on that version. After `setup` or `update --apps`, `eboot.bin` and
  `sce_module/libc.prx` should be mode 755 when the FTP server accepted `CHMOD`.
- PS5LM 0.13.0 (`contentVersion` `01.013.000`) keeps those same interfaces. It adds an optional inference API
  key, keyless `Host` restrictions and same-origin browser access by default.
- PS5LM's bundled `ps5lm-ftpsrv` listens on `127.0.0.1:2123` only. The companion still talks to `ftpsrv.elf` on
  port 2121. A process list that shows `ps5lm-ftpsrv` must not be treated as the companion FTP server.
- llama-server (8081) only listens once a model is loaded; ps5-exporter listens on 9100.

## Checklist

Start the companion with `PS5__Consoles__<id>__Host=<console>` and open the dashboard.

1. **No model, app not started**: status shows the console and variant after the app has run once; Models lists the
   files on the console.
2. **Load**: press Load. The command file disappears within a few seconds, the status reads *Loading model* for the
   whole restart (minutes for large models), then *Ready* with the model name once 8081 answers.
3. **Command not consumed**: stop the app, press Load. The dashboard warns that the command is waiting and does not
   claim the model is loading forever.
4. **Unload**: press Unload. The app restarts without a model and the status returns to *No model loaded*.
5. **Download**: queue a small GGUF. Watch download then upload progress; the file appears under `models/` only
   when complete (never as `.part` in the model list); the Models page shows it afterwards. On internal storage
   with the pinned ftpsrv fork, a multi-hundred-megabyte upload should sit near 100 MB/s rather than the ~65 MB/s
   of `v0.21.1-nefarius.1`.
6. **Interrupted upload**: pull the network cable or sleep the console mid-upload. The transfer fails, no partial
   `.gguf` remains, and queuing the file again reuses the verified download from the cache.
7. **Storage**: with ps5-exporter running, free space shows on the dashboard and a download larger than the free
   space is refused before downloading. Without it, uploads are attempted.
8. **App storage**: on a sandboxed PS5LM Plus, loading a model from `/app0/models` works and uploads land in the
   sandbox folder. On PS5LM 0.11.0 through 0.13.0 with `/data` closed, load, unload and upload use
   `/mnt/sandbox/PPSA99575_000/download0/PS5LM`. A console still on 0.9.1 or 0.10.0 keeps using `/data/PS5LM`.
   On 0.12.0, Downloads may show `q8_0/q4_0` when that cache fits. Confirm Payload Manager's process list can
   show `ps5lm-ftpsrv` while FTP on 2121 still answers, and that `update --restart` still hands over `ftpsrv.elf`.
9. **Both installed**: with both apps present and `PS5:Consoles:{id}:Variant` unset, the dashboard explains how to choose.
10. **App check**: use the pinned fork `v1.4.2` on port 7007. The *PS5LM app* card lists both titles
    as installed and marks the running one as running (`running_app`, including while the home screen has focus). The
    VoidShell payload row is Verified. `/api/version` still reports frozen `version` `V1.1`; `semver` identifies the fork tag.
    A console still on `v1.4.1`, `v1.3.0`, `v1.2.0` or `v1.1.1-nefarius.5` keeps working and is flagged as older than the pin.
11. **App launch**: stop PS5LM, press Launch on its row. The app opens on the TV and the dashboard confirms the launch.
    Repeat via REST while the app runs: expect `200` and an already-running message. On v1.3.0 expect `202` (queued only).
    With the fork stopped, Launch is unavailable and the VoidShell payload row stays unhealthy.
12. **App close**: with PS5LM running, press Close. The `quit` file disappears within a few seconds, the app exits to the
    home screen and the row reads *Not running*. With the app stopped, Close is not offered.

## Two consoles

Configure two consoles (`PS5__Consoles__a__Host`, `PS5__Consoles__b__Host`) and repeat the relevant steps:

13. **Navigation**: the drawer lists both consoles with status, models and downloads. Opening a console puts its id
    in the address (`/consoles/<id>`), the top bar names that console, and the other console keeps updating (power
    one off: only its entry turns disconnected).
14. **Isolation**: load a model on console A; console B's status and model list do not change.
15. **Parallel downloads**: queue a file to both consoles. Both transfers progress at the same time; a second file
    to the same console waits until the first finishes.
16. **Unreachable console**: with console B off, transfers and commands for A still work and B's calls return `503`.
17. **Restart**: restart the companion mid-transfer on both consoles; each resumes on its own console.
18. **Copy between consoles**: with the same model only on console A, use **Copy** on its Models page and select console B.
    The file appears on B under the chosen storage location, A's copy is unchanged, and B's Downloads page shows the
    upload as coming from A. Copying again reports that B already has the file and does not replace it.
    Right-click A in the drawer and use **Copy models from this console...** for the same dialog.
19. **Drawer console actions**: right-click a console. **Test connection** runs the same checks as Manage consoles.
    **Edit** and **Delete** appear for a console added in the companion. Delete asks for confirmation and names the
    console and host; cancelling leaves it in place. Delete is refused while a transfer or a copy is running.

Record any difference (especially in ftpsrv listings, rename behaviour and command-file timing) as a test fixture.

## PS5LM 0.13.0 release checks

These are pending hardware checks for the Companion integration, not test results. Run them with a model loaded
where an inference check needs port 8081.

- [ ] **Keyless direct:** Configure a console IP or local name and leave the app's key off. Check direct
  `/metrics` and `/v1/models`, Companion status, and a gateway request. Confirm normal polls do not fetch
  `settings.json` or `env.txt` for authentication.
- [ ] **Keyed direct and gateway:** Enable **Settings → Chat → API key**. Confirm a direct request to a
  protected endpoint fails without the key and succeeds with the console Bearer key. Confirm Companion recovers
  after a direct `401`, using FTP on the same verified console peer, and that status, self-test and gateway
  requests work. Repeat with `LLAMA_API_KEY` from `env.txt`, rotate the key, then turn authentication off.
  Check that logs, errors and UI do not expose the key, and that gateway requests are not replayed on `401`.
- [ ] **Host and browser boundaries:** With the console key off, compare a keyless request through a local
  console name with one through a configured public FQDN resolving to the same IP. The latter should be rejected
  until the console explicitly allows it; verify the exact-origin mitigation in
  [setup](setup.md#ps5lm-0130-inference-access). Check that a same-origin browser request to Companion `/v1/...`
  works and a cross-origin browser request is rejected at Companion, including when Companion authentication is
  off. Check that direct cross-origin browser requests to PS5LM are refused with the upstream defaults.
- [ ] **Auto-load:** With `api_key` set, edit the startup model through Companion. Verify the key is unchanged
  without recording its value, then restart the app and confirm that the selected model loads and the key
  still works.
- [ ] **Fit estimates:** Compare a known oversized, streamable MoE GGUF (include a `qwen4exp` example) with an
  oversized dense model. Look for an `MiB MoE stream` result only for the eligible model on PS5LM 0.13.0.
  Confirm the dense file still does not fit, and repeat the estimates on PS5LM 0.12.0, PS5LM Plus, and a test
  console with an unreadable version. Those consoles should not show a streamed fit. On 0.13.0, also verify
  actual load and generation from the target drive; the fit result is not proof of either.
- [ ] **Atomic commands and mixed versions:** Repeat Load, Unload and Close on 0.13.0 and an older supported
  app. Check FTP operations for temporary-file uploads followed by renames to the final command names. Verify
  those commands are consumed and no temporary files remain. During a controlled rename failure, verify the
  temporary file is cleaned up if FTP is still available. Check `update --apps --restart-apps` uses the same
  publish sequence for `quit` and relaunches the app after the update.
