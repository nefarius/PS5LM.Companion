# Inference gateway

Opt-in. The companion can serve the OpenAI, Anthropic and System One APIs on its own port and spread requests over
consoles that run the same model, so clients get one base URL (`http://<companion>:8080/v1`). It is off until a
pool exists. A pool added in the dashboard starts serving without a restart. Forwarding uses [YARP](https://github.com/dotnet/yarp) and streams request and response bodies.

Forwarding and Self Test connect directly to the observed IP and preserve the configured HTTP `Host`.
If a proxy hides the server address, allow the companion to read `/metrics` and `/v1/models` directly too.
If it cannot confirm the same model on the direct connection, the gateway returns 503 and Self Test skips
the console without sending the prompt.

## Configure a pool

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

## Routes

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

## Routing behavior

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
- In one measured setup, slow first replies came from prompt processing on the console, not the gateway; see [docs/app-arguments.md](app-arguments.md).
- Pools from configuration stay read-only. Pools added in the dashboard are stored in `data/inference-pools.json` and apply without a restart. Each alias needs consoles loaded with the same model; this does not load models.
- **Download to missing consoles:** the button on each pool card (and `POST /api/inference/pools/{alias}/sync`) finds a pool console
  that has the model and learns where it came from: first the finished entries of PS5LM's `downloads.json` in its state folder
  (the PS5LM in-app download list; renamed copies are skipped), then the companion's own completed transfers. It then queues the
  same Hugging Face download on each pool console that lacks the file; progress shows on that console's Downloads page.

## Known limitations

These edge cases are related to editing consoles and pools while requests are in flight. For storage and health-probe limitations, see [Configuration](configuration.md#known-limitations).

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
- A pool alias of exactly 100 characters before the wildcard is accepted now but rejected by older builds on rollback, which withhold that pool.
- A pool sync that overlaps a console rename can report a download as queued after the rename removed its queue.
