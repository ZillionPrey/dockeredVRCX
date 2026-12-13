<div align="center">

# <img src="./images/VRCX.ico" width="64" height="64"> dockeredVRCX

**[VRCX](https://github.com/vrcx-team/VRCX), the VRChat companion app — as a self-hosted web service you open in any browser.**

[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform: linux/amd64](https://img.shields.io/badge/platform-linux%2Famd64-2496ed?logo=docker&logoColor=white)

</div>

This fork packages VRCX as a **server-side web service** instead of a desktop program: the Vue
frontend is served over HTTP, the .NET backend runs in a container, and a WebSocket bridge
replaces the Electron IPC layer. There is no VRChat client, Wine or display server involved —
the container talks to the VRChat API directly. Everything that doesn't require the game running
on the same machine works exactly like the desktop app: login, friends, feed, messages, groups,
avatars/worlds, inventory, screenshots, search, themes, and your local SQLite database.

## Quick start

```sh
docker compose up -d --build
```

Open <http://localhost:8063> and log in with your VRChat credentials. Done.

Without compose:

```sh
docker build -t dockered-vrcx .
docker run -d --name vrcx -p 8063:8063 -v vrcx-data:/app/data dockered-vrcx
```

## What works, what doesn't

The web UI is the unchanged upstream app; a container just has no VRChat process, no game logs
and no desktop shell. Desktop-only features stay in the UI and degrade gracefully — they simply
have nothing to show or do:

| Works in the web service                          | Desktop-only (inert in Docker)                                  |
| ------------------------------------------------- | --------------------------------------------------------------- |
| Login, 2FA, QR login                              | Game log / activity detection (reads VRChat's log file)         |
| Friends, feed, messages, notifications, invites   | Discord Rich Presence (needs a local Discord client)            |
| Avatar / world / group management, uploads        | VR overlay window                                               |
| Search, heatmaps, friend history, notes           | Auto-launch apps on VRChat start                                |
| Screenshots + metadata, themes, web notifications | Crash restart / process monitoring, tray icon                   |
| SQLite-backed data, export/import                 | Native file/folder pickers (browser equivalents where possible) |

## Configuration

| Environment variable | Default     | Purpose                                             |
| -------------------- | ----------- | --------------------------------------------------- |
| `VRCX_WEB_PORT`      | `8063`      | HTTP port the host listens on                       |
| `VRCX_WEB_ROOT`      | `/app/html` | Directory with the built frontend                   |
| `VRCX_CONFIG_DIR`    | `/app/data` | Data directory: SQLite database, config, cookies    |
| `VRCX_PROXY`         | unset       | Optional upstream HTTP proxy for VRChat API traffic |
| `VRCX_WEB_PASSWORD`  | unset       | Password for the web UI login (unset = open access) |

All state lives in `VRCX_CONFIG_DIR`. The compose file mounts a named volume there, so sessions
and the database survive container recreation; swap in a bind mount if you prefer a host path.
The container runs as an unprivileged user and exposes `/health` for probes.

> **Security:** set `VRCX_WEB_PASSWORD` to put the instance behind a login screen — the gate
> covers the UI _and_ the API bridge, so nothing that can touch your VRChat account is reachable
> without it. The gate speaks plain HTTP, though: for exposure beyond your LAN, still terminate
> TLS at a reverse proxy. See [DOCKER.md](DOCKER.md) for the access-control details, compose
> examples, nginx snippets and data-persistence notes.

## How it works

- **Frontend** — the upstream Vue 3 / Pinia app, built unchanged with vite; a small injected
  shim (`Dotnet/VRCX-Web/bridge.js`) provides `window.interopApi` / `window.electron` in the
  browser.
- **Backend** — the upstream `VRCX-Electron` .NET assembly, reused as-is. All VRChat API traffic
  is proxied through the server-side `WebApi` (cookie jar included), so there are no CORS or
  key-exposure concerns in the browser.
- **Bridge** — `VRCX-Web` (ASP.NET Core) serves the UI and mirrors the Electron
  `callDotNetMethod(className, methodName, args)` IPC surface over a `/interop` WebSocket.
- **Init** — the host mirrors the Electron main-process startup sequence (storage, program,
  SQLite, WebApi, log watcher, system monitor); desktop-only components stay callable and idle.

## Development

Run it natively without Docker:

```sh
npm ci
npx vite build src
VRCX_WEB_ROOT=build/html VRCX_CONFIG_DIR=/tmp/vrcx-data dotnet run --project Dotnet/VRCX-Web
```

The Docker image is a three-stage build (`node:24` → `dotnet/sdk:10.0` → `dotnet/aspnet:10.0`);
see [Dockerfile](Dockerfile) and [DOCKER.md](DOCKER.md).

## Screenshots

<div align="center">
<table>
  <tr>
    <td align="center"><img src="https://github-production-user-asset-6210df.s3.amazonaws.com/82102170/251994190-5e6a961e-b2fe-4d3b-bf66-455d8626b8bf.png" alt="login"></td>
    <td align="center"><img src="https://github-production-user-asset-6210df.s3.amazonaws.com/82102170/251987020-9839a2c9-47db-4271-b1bf-8e07669a7056.png" alt="feed"></td>
  </tr>
</table>
</div>

## Is VRCX against VRChat's TOS?

**No.**

VRCX is an external tool that uses the VRChat API to provide the features it does.
It does not modify the game in any way, only using the API responsibly to provide the features
it does. It is not a mod, or a cheat, or any other form of modification to the game.
To see VRChat's stance on API usage, see the #faq channel in the VRChat Discord.

---

This is a fork of [VRCX](https://github.com/vrcx-team/VRCX) by pypy and contributors; the
desktop app, its feature set and its documentation live upstream. Docker/web packaging added
here is MIT-licensed, same as upstream.

VRCX is not endorsed by VRChat and does not reflect the views or opinions of VRChat or anyone
officially involved in producing or managing VRChat properties. VRChat and all associated
properties are trademarks or registered trademarks of VRChat Inc. VRChat © VRChat Inc.
