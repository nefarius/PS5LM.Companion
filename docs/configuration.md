# Configuration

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
| `PS5:Consoles:{id}:DiscoveryCacheSeconds` / `LoadGraceSeconds` | 30 / 600 | How long an app installation lookup, the VoidShell title library, and the elfldr listening probe are reused (`0` disables those caches); how long the status stays "loading" after a load request while port 8081 is closed |
| `PS5:Consoles:{id}:UpdateCheckIntervalMinutes` | 360 | Background hash check for pinned payloads; `0` disables scheduled checks (the status page can still run one) |
| `Companion:AccessToken` | none | Shared secret for the dashboard and `/api` (bearer token or login cookie) |
| `Companion:AllowAnonymous` | false | Allow a network listener without a token (trusted networks only). A blank `Companion:AccessToken` is rejected at startup, never read as anonymous |
| `Companion:DataDirectory` | `data` | Download cache, transfer list and `consoles.json` (`/data` in the Docker image; mount a volume) |
| `HuggingFace:Token` | none | Access token, only for gated or private repositories |
| `HuggingFace:BaseUrl` | `https://huggingface.co` | Hub API and download base URL |
| `HuggingFace:DefaultBudgetGib` | 11.38 | GiB assumed free when `app.log` has no GPU memory line. The fit check uses that line when the app wrote one; see [docs/downloads.md](downloads.md) |
| `Inference:Pools:{alias}:Model` / `Consoles:{n}` | none | Opt-in [inference gateway](inference-gateway.md): the model and the consoles that serve it |
| `Inference:Pools:{alias}:AlternateNames:{n}` | none | Extra `model` names (exact, or a prefix ending in `*`) that reach the pool |
| `Inference:MaxConcurrentPerConsole` / `MaxQueuedRequests` / `QueueTimeoutSeconds` | 1 / 16 / 30 | Requests per console at once; waiting requests across all pools; how long a request waits (see [Inference gateway](inference-gateway.md)) |
| `Inference:UpstreamTimeoutSeconds` / `MaxRequestBodyMegabytes` | 900 / 32 | Silence timeout for a forwarded request; body size read to find the model |
| `Inference:AffinityMinutes` | 30 | How long a conversation keeps preferring the console that served it last (prompt cache reuse); 0 turns it off |

## Dashboard access and reverse proxies

The companion refuses to start on a non-loopback address without `Companion:AccessToken`, unless
`Companion:AllowAnonymous` is set. The check covers `urls`/`ASPNETCORE_URLS`, `HTTP_PORTS`, `HTTPS_PORTS` and
`Kestrel:Endpoints`. The token travels in clear text over plain HTTP: put the companion behind a TLS reverse proxy
(the login cookie is marked `Secure` on HTTPS) unless the network is trusted.

With `Companion:AccessToken` set, the browser is sent to `/login` once and keeps an HttpOnly cookie that holds a data-protected, 30-day session proof, not the token itself (`POST /logout` clears it). Behind a TLS-terminating proxy on the same host, `X-Forwarded-Proto` is honoured so the cookie gets `Secure`; proxies on other addresses are not trusted unless you configure them (for example `ASPNETCORE_FORWARDEDHEADERS_ENABLED`).

## Managing consoles in the dashboard

The dashboard uses Blazor Server with MudBlazor and needs no extra configuration for live updates. Polling continues
in the background for every console. The Status, Models, and Downloads pages live at `/consoles/{id}`,
`/consoles/{id}/models`, and `/consoles/{id}/downloads`; the URL selects the console, and the top bar shows its name.
The drawer links to those same pages. The Inference page is at `/inference`.

**Manage consoles** (`/settings/consoles`): add, edit, rename and remove consoles, scan the local network for them, and test settings before saving. The same test, edit and delete actions are on each console in the drawer; delete asks for confirmation and is refused while a transfer or copy is still running. A scan confirms over FTP, and through VoidShell on port 7007 when FTP is closed or the login fails (including a console that has neither app installed yet). When reverse DNS yields a name that points back at the address, that name is offered and the address can still be chosen.

## Known limitations

- A stored console that fails to load (a setting of the wrong type, say) stays untouched in the console file, and other consoles keep loading and saving beside it. An older build that reads the whole file at once rejects such a mixed file and loads no stored consoles, so before rolling back, fix or remove the entry the logs report as kept.
- A rejected entry in `consoles.json` that you repair by hand while Companion is running can be overwritten by the next save from the in-memory list. Stop Companion, repair the file, then start it again.
- If the current `consoles.json` cannot be read during a save, malformed entries that would have been retained may be dropped when the file is replaced.
- The health probe reads `PREFERHOSTINGURLS` only from `ASPNETCORE_PREFERHOSTINGURLS` (and the other sources it documents), not from every effective configuration source, so it may probe a different listener than the host selects. A listener whose DNS name resolves to another host inside a container can also be mistaken for local health.
- A stored console entry with both `id` and `Id` keys is matched by its first exact-case `id`, not by the deserializer's last-wins rule, so saving a console with that id may replace or keep the wrong malformed entry.
