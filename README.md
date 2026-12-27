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

## Features

Manage one or more consoles from a browser, even before a model is loaded. Companion runs on a PC, NAS, or Raspberry Pi and doesn't require changes to either PS5 app.

- Check whether a console is disconnected, waiting for a model, loading, ready, or generating. See live telemetry when llama-server or ps5-exporter is available.
- Load, unload, delete, or copy GGUF models and [choose a model to load at app startup](docs/auto-load.md).
- Find models on Hugging Face, [estimate whether they fit](docs/downloads.md), and track downloads and uploads in a separate queue for each console.
- Check console services and launch the app or installed payloads from the dashboard.
- Optionally give clients [one inference endpoint](#inference-gateway) for consoles running the same model.

## Quick start

If your PS5 isn't ready yet, start with [console setup](#setting-up-a-fresh-console). Otherwise, run the [published Docker image](https://hub.docker.com/r/containinger/ps5lm-companion). Replace `192.168.1.50` with your PS5's address and `unique-secret` with your own secret:

```sh
docker run -d --pull always -p 8080:8080 -v ps5lm-companion:/data \
  -e PS5__Consoles__ps5__Host=192.168.1.50 \
  -e Companion__AccessToken=unique-secret \
  containinger/ps5lm-companion
```

Open `http://localhost:8080/` on the machine running Companion, or use that machine's address from another device. Sign in with the secret you set. You can also omit the console host variable and add the console under **Manage consoles**; this lets you edit its settings in the dashboard.

`:latest` follows stable releases. Use a version tag to stay on one release; prereleases have their own tags. See [configuration](docs/configuration.md) for all settings and how to use HTTPS when the network isn't trusted.

## Console setup and updates

### Setting up a fresh console

If your jailbroken PS5 is running only PS5 Payload Manager, `setup` installs the required payloads and your chosen app. This command prepares the console; it doesn't start the dashboard.

```sh
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  setup --host 192.168.1.50 --variant ps5lm --upgrade-payload-manager
```

Use `--variant ps5lmplus` for PS5LM Plus. See the [setup guide](docs/setup.md) for prerequisites, boot settings, and native CLI examples.

### Updating a console

Run `update --check` to see what differs from this Companion release without changing the console:

```sh
docker run -it --rm --pull always -v ps5lm-companion:/data containinger/ps5lm-companion \
  update --host 192.168.1.50 --check
```

Remove `--check` to apply changes. Add `--apps` to update an installed PS5LM or PS5LM Plus app; newer versions are kept unless forced. The [update guide](docs/update.md) covers restarts, boot settings, and updating multiple consoles.

## Dashboard

The overview shows all consoles. With only one console, the dashboard opens its Status page directly. Each console's Status, Models, and Downloads pages have their own shareable URL and update live.

- **Status:** See the loaded model, generation speed, sensors, storage, and console service health.
- **Models:** Load, unload, [delete](docs/model-deletion.md), or [copy](docs/downloads.md#copying-a-model-to-other-consoles) models and set the startup model.
- **Downloads:** Find and queue Hugging Face files, check estimated fit, and track or cancel transfers.
- **Inference:** Manage pools, test or benchmark their consoles, and download the pool model to consoles that lack it.
- **Manage consoles:** Add, edit, rename, or remove consoles, scan the local network, and test a connection before saving.

The dashboard remembers your sign-in with a [login cookie](docs/configuration.md#dashboard-access-and-reverse-proxies).

## Inference gateway

Create a pool on the **Inference** page to give OpenAI, Anthropic, or System One clients one base URL (`http://<companion>:8080/v1`). Each pool routes requests to consoles with the same model already loaded. You can also configure a pool with Docker environment variables:

```sh
-e Inference__Pools__qwen__Model=Qwen3-8B-Q4_K_M.gguf \
-e Inference__Pools__qwen__Consoles__0=living-room \
-e Inference__Pools__qwen__Consoles__1=den
```

See the [inference gateway guide](docs/inference-gateway.md) for client routes, alternate model names, and routing settings.

## Documentation

- **Install and manage:** [Console setup](docs/setup.md), [updates](docs/update.md), [configuration](docs/configuration.md), and [Payload Manager recovery](docs/payload-manager-restart.md).
- **Work with models:** [Downloads and copying](docs/downloads.md), [startup model](docs/auto-load.md), and [deleting models](docs/model-deletion.md).
- **Integrate:** [REST API](docs/api.md) and [inference gateway](docs/inference-gateway.md).
- **Develop and test:** [Website development](website/README.md) and [real-console verification](docs/real-console-verification.md).
- **Notes and proposals:** [llama-server arguments](docs/app-arguments.md), [app control API proposal](docs/control-v1-proposal.md), and [MCP agent runtime plan](docs/mcp-agent-runtime-plan.md) (not implemented).

## Support scope

- **Companion:** Linux, Windows, or macOS with .NET 10, or Docker on Linux (`amd64` or `arm64`).
- **PS5:** A jailbroken console with PS5LM (`PPSA99575`) or PS5LM Plus (`PPSA99581`) and ftpsrv (default port 2121). New installs use PS5LM 0.13.0 or PS5LM Plus 0.8.3; see [app version compatibility](docs/setup.md#app-versions-on-one-companion) for existing installs.
- **Console services:** App status and launch require the [pinned VoidShell fork](docs/setup.md#voidshell-fork-build) (7007). Payload launch requires PS5 Payload Manager (8084) and an already-listening elfldr (9021).
- **Not supported:** Force-killing the app or detecting payloads that leave no running process. Companion changes only the two [model auto-load settings](docs/auto-load.md) in the app's settings file.

## Build

Prerequisite: .NET SDK 10.0.100 or newer (`global.json`).

```sh
dotnet restore PS5LM.Companion.slnx
dotnet build PS5LM.Companion.slnx -c Release
dotnet test PS5LM.Companion.slnx -c Release
```

### Building from source

You also need Docker Engine or the Docker CLI. Replace the example host and access token before running the container.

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
