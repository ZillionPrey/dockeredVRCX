# VRCX in Docker

This repository can build a Docker image that runs VRCX as a web app: the Vue
frontend is served by an ASP.NET Core host (`Dotnet/VRCX-Web`) that reuses the
existing `VRCX-Electron` .NET backend and bridges the browser to it over a
WebSocket (`/interop`), replacing the Electron IPC layer.

Everything that does not require VRChat running on the same machine works the
same as in the desktop builds: login, friends, feed, messages, inventory,
groups, screenshots, settings, local SQLite database, etc.

## Quick start

```sh
docker compose up -d --build
```

Then open <http://localhost:8063>.

Without compose:

```sh
docker build -t dockered-vrcx:latest .
docker run -d --name vrcx -p 8063:8063 -v vrcx-data:/app/data dockered-vrcx:latest
```

## Updating

The frontend is stamped with the git commit it was built from
(`VITE_GIT_COMMIT`), and the app compares that stamp against the latest
commit on GitHub (default branch of `ZillionPrey/dockeredVRCX`) once per hour
and on demand. When a newer commit exists, the UI shows an update badge and
the update dialog explains how to apply it.

To update, pull and rebuild on the server, restamping the new commit:

```sh
git pull
VITE_GIT_COMMIT=$(git rev-parse HEAD) docker compose up -d --build
```

Open tabs notice the new build on their own (the shell is served
no-store and asset filenames are content-hashed) and reload within a few
minutes — no manual refresh needed.

Building without `VITE_GIT_COMMIT` simply disables update detection (badge
and buttons stay hidden).

## Configuration

| Environment variable | Default     | Purpose                                             |
| -------------------- | ----------- | --------------------------------------------------- |
| `VRCX_WEB_PORT`      | `8063`      | HTTP port the host listens on                       |
| `VRCX_WEB_ROOT`      | `/app/html` | Directory with the built frontend                   |
| `VRCX_CONFIG_DIR`    | `/app/data` | VRCX data dir (SQLite database, config, cookies)    |
| `VRCX_PROXY`         | unset       | Optional upstream HTTP proxy for VRChat API traffic |
| `VRCX_WEB_PASSWORD`  | unset       | Password for the web UI login (unset = open access) |
| `VRCX_SERVER_LOGGING`| enabled     | Server-side friend activity logging (see below)     |
| `VRCX_SERVER_LOG_INTERVAL` | `60`  | Friend-presence polling period in seconds (min 15)  |

### Persistence

All state lives in `VRCX_CONFIG_DIR`. The compose file mounts a named volume
(`vrcx-data`) at `/app/data`, so login sessions, settings and the database
survive container recreation. To keep the data in a host directory instead,
replace the volume with a bind mount, e.g. `- ./vrcx-data:/app/data`.

The container runs as the unprivileged `vrcx` user; make sure any bind mount
is writable by UID 1000-range system users or adjust ownership.

### Access control

By default the instance is open: anyone who can reach the port wields your
VRChat session. Set a password to require a login:

```sh
echo 'VRCX_WEB_PASSWORD=your-password' >> .env   # keep .env out of git
docker compose up -d
```

With `VRCX_WEB_PASSWORD` set, the host fronts every route except `/health`
with a session-cookie login: the UI, the `/interop` WebSocket bridge, the
`/pipeline` relay and all assets are gated, so nothing that can touch the
account is reachable without the password. Behaviour:

- Sessions last 30 days and slide on activity; the cookie is HttpOnly and
  SameSite=Lax. Sessions are in-memory, so a container restart logs
  everyone out.
- Failed logins are throttled per IP (10 attempts per 10 minutes).
- Visit `/logout` to end the session.
- The login form only accepts same-origin `?next=` targets (no open
  redirects).
- The gate is plain HTTP with no `Secure` cookie flag — fine on a trusted
  LAN, but terminate TLS at a reverse proxy for anything broader.

Leaving `VRCX_WEB_PASSWORD` unset (the default) keeps the old open
behaviour.

### Health check

`GET /health` returns `{"status":"ok"}` and can be used for probes. It
stays open even when the password gate is enabled.

### Server-side friend activity logging

The web UI only records friends' **Online/Offline** feed entries while a
browser tab is open — its update loop and the VRChat pipeline WebSocket live
in the page, so with no device on the site those events are missed. The
container therefore also runs a small background logger (`FriendActivityLogger`
in `Dotnet/VRCX-Web`) that keeps writing the same `feed_online_offline` rows
around the clock, independent of any open tab.

It reuses the logged-in VRChat session (the cookies in the database) and the
same endpoints the frontend uses, so no extra credentials are needed:

- Every `VRCX_SERVER_LOG_INTERVAL` seconds (default 60) it fetches the
  online/active friends list and diffs it against the last seen presence.
- Once an hour it also walks the offline page so added/removed friends stay
  in sync.
- Transitions follow the frontend's rules and its 170 s pending-offline delay
  that absorbs presence flapping; world/group names are resolved for each
  entry.
- Inserts use the frontend's dedupe rule (widened to 5 minutes for the
  server), so an open tab and the background logger never double-log the same
  event. The first scan after start-up only seeds the current presence and
  writes nothing.

It is **enabled by default**. To turn it off, add to `.env` next to the
compose file:

```sh
echo 'VRCX_SERVER_LOGGING=false' >> .env
docker compose up -d
```

Watch it work with `docker compose logs -f vrcx` — lines are tagged
`[friend-activity]`.

### Pipeline relay (`/pipeline`)

VRChat binds the account's auth token to the IP address that issued it: a
pipeline WebSocket opened from any other IP is rejected with
`authToken doesn't correspond with an active session`. In the web deployment
every API call — and the login that produced the cookie — comes from the
container, while the browser opening the pipeline connection sits on a
different IP, so pages can never connect to `pipeline.vrchat.cloud` directly.

The host therefore relays the pipeline itself: pages connect to the local
`/pipeline` endpoint (gated like everything else), the server fetches a fresh
auth token, opens the upstream connection from its own IP and forwards events
to the page. The pipeline is receive-only, so nothing is sent upstream; each
open tab gets its own relayed connection. Log lines are tagged
`pipeline-proxy`.

## Reverse proxy / HTTPS

The password gate works behind a proxy as-is (same-origin cookies); `/login`
and `/logout` are proxied like any other route.

The app uses hash-based routing, so no SPA fallback rules are needed — proxying
`/` and `/assets/` (plus the WebSocket upgrades for `/interop` and
`/pipeline`) is enough. The bridge resolves `/interop` relative to the page
path, so mounting the app under a sub-path (e.g. `location /vrcx/`) works as
long as the proxy forwards the path unchanged and supports WebSocket
upgrades:

```nginx
location /vrcx/ {
    proxy_pass http://127.0.0.1:8063/;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
}
```

## Desktop-only features

These are gone or degrade gracefully in the container (the backend classes
stay callable and simply do nothing game-related):

- **Game log, activity detection, Discord Rich Presence and the VR overlay** —
  removed from the web UI; there is no game or local Discord client in a
  container anyway.
- **Tray icon / window management / native file dialogs** — replaced with
  browser equivalents (web notifications, clipboard read) or no-ops.

## Build notes

- Frontend stage: `node:24-bookworm-slim` + `npm ci` + `vite build src`. The
  build stamps `VITE_GIT_COMMIT` (see Updating below) into the bundle.
- Backend stage: `dotnet/sdk:10.0`, published framework-dependent for
  `linux-x64` with `-p:Platform=x64` (required by `Dotnet/Directory.Build.props`).
- Runtime stage: `dotnet/aspnet:10.0` plus `libfontconfig1` (SkiaSharp).

## Local (non-Docker) verification

The web host also runs natively, which is handy for debugging:

```sh
npm ci
npx vite build src
VRCX_WEB_ROOT=build/html VRCX_CONFIG_DIR=/tmp/vrcx-data dotnet run --project Dotnet/VRCX-Web
```
