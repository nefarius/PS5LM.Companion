# Whether a Hugging Face model fits

The Downloads page estimates whether a search result can load on the selected console. The estimate is the same one PS5LM's own model page makes (`ps5/app/model_plan.cpp`): the longest context and the best KV-cache type that fit in the free GPU memory, or a line saying how much a 4k context would need. It is an estimate. It does not check whether the pinned llama.cpp build knows the architecture, and downloading stays available either way.

## What the page shows

Search results that include a parameter count get a rough chip based on estimated weights and the selected console's
MoE streaming support:

| Chip | Meaning |
|---|---|
| likely fits | A 4.5-bit quant, plus 1 GiB of reserve, fits in the free memory |
| low-bit only | Without MoE streaming support, a 2.7-bit quant (about Q2_K) plus the reserve fits, but a 4.5-bit quant plus the reserve does not |
| too big | Without MoE streaming support, even a 2.7-bit quant plus the reserve is larger than the free memory |
| check files | With MoE streaming support, a 4.5-bit quant plus the reserve is larger than the free memory; lower-bit quants or streamed MoE files may still fit |

A repository with no parameter count has no chip. The repository hint (`RepoFit`) is not a verdict for any
particular file: open a repository marked **check files** to see which files fit. The hide-too-big switch is off
by default and hides only repositories marked **too big** and files with a **Too big** verdict. Repositories
marked **check files** stay visible.

Opening a repository checks each top-level model file:

- Without MoE streaming support, weights plus 1 GiB over the budget are **Too big** without reading the file.
- Other candidates get a range request for the first 16 MiB. The companion reads the GGUF metadata and runs the planner. A fit shows the context and the cache type, for example `Fits - 64k, q4_0`. The tooltip is the planner's line (`64k context, q4_0 cache: 11.2 of 11.4 GiB`).
- A header that cannot be read, or a packing llama.cpp refuses (PrismML PQ2_0 and PTQ1_0), is **Unknown**.
- A split model (`name-00001-of-00003.gguf`) is judged from the sum of its parts, on the first part, when every part is listed. A missing part is **Unknown**, except when streaming is unavailable and the listed parts already exceed the size limit. The other parts have no verdict.

Two files are checked at a time. A result is remembered by the file name together with its SHA-256, or by the repository and name when the hub has no hash, and by the budget it was planned against. The name stays in the key because a preset can cap the context from the file name.

## Where the budget comes from

The app writes a line to `app.log` when it opens the GPU:

```
device 1 Vulkan0 (AMD Radeon ...): 11.38 / 14.00 GiB free
```

The last line that is not the CPU device is the free memory. `settings.json` supplies `ctx_cap` (default 65536) and `kv_type` (`auto`, `f16`, `q8_0`, `q8_0/q4_0` or `q4_0`). A missing file, a log with no GPU line, a log larger than 8 MiB, or a console that cannot be read, uses `HuggingFace:DefaultBudgetGib` (11.38, the memory PS5LM was calibrated at). The caption under the file list says which one was used.

Automatic planning may choose `q8_0/q4_0` only on PS5LM 0.12.0 or newer. That type stores keys as `q8_0` and values as `q4_0`. PS5LM 0.11.0 and older, PS5LM Plus, and a console whose `param.json` cannot be read, stay on `f16`, `q8_0` and `q4_0` unless `settings.json` forces `q8_0/q4_0`.

While the page stays open it rereads the budget every 30 seconds, and replans the open repository when the memory,
settings or supported planner modes change. Cached verdicts also distinguish these modes.

PS5LM Plus's planner omits the extra compute-buffer terms, about half a GiB at most for a vision or decision model. The companion uses the PS5LM formula for both apps, which is slightly conservative for Plus.

## Streamed MoE estimates

Only a console identified as running PS5LM 0.13.0 or newer gets `--moe-stream` estimates. PS5LM 0.12.0 and older,
PS5LM Plus, and consoles with a missing or unreadable version keep the previous planner. On a supported console,
Downloads checks complete GGUFs even when their weights exceed the budget. It tries a normal fit first; if that
fails, it can estimate a streamed fit for an oversized mixture-of-experts model with at least eight experts
(including `qwen4exp`, which streams expert and embedding rows). This does not make oversized dense models fit.
The planner recognizes `qwen4` in file names; the streaming decision uses the architecture and expert count
from the GGUF metadata.

A streamed fit includes the estimated cache size in the tooltip (`… MiB MoE stream`). The estimate keeps some
weights resident and budgets for a cache, context and transient allocations. The model still needs its full size
on disk, and speed depends on reading experts from the drive. The [upstream release notes](https://github.com/cobanov/PS5LM/releases/tag/v0.13.0)
warn that a failed expert read can stop the app. Companion doesn't load the model or force streaming based on this
estimate; PS5LM chooses its launch arguments on the console.

## Copying a model to other consoles

The Models page and each console's drawer menu can copy `.gguf` files that are already on that console, including vision projectors, to one or more other configured consoles. Inference-pool membership is not required.

- The source file is read once into the companion cache, then checked for size and SHA-256.
- Each destination uses a storage location that accepts uploads. The default is that console's first upload location; a removable drive is used only when it is mounted and selected.
- A destination that already has the same file name is left unchanged. The copy does not overwrite it.
- Two selected files that would write the same name onto the same location are rejected.
- The source console is not a destination of its own copy.
- Each destination upload is an ordinary transfer: `name.gguf.part`, then rename. Cancel one upload from that console's Downloads page, or cancel the whole batch with `DELETE /api/model-copies/{batchId}`.
- A restart continues an unfinished copy. A half-read cache file is discarded and the source is read again. A finished batch drops its cache.
