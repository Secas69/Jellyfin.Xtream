# Optional Cloudflare WARP egress for provider traffic

Date: 2026-12-16
Branches: master

## Goal

Add an optional configuration switch `UseWarp` that routes all traffic between the plugin and the Xtream
provider through Cloudflare WARP. The plugin manages the complete runtime itself (download and verify the
open-source usque client, register once, start and monitor the local SOCKS5 proxy), so the only user-facing
setting is the switch. Every stream type (live TV, VOD, series, catch-up, recordings) and provider-hosted
artwork is fetched by the plugin, so Jellyfin clients and FFmpeg never connect to the provider directly
while WARP is enabled.

## Scope

- Files/directories: `Jellyfin.Xtream/Configuration/PluginConfiguration.cs`,
  `Jellyfin.Xtream/Configuration/Web/XtreamCredentials.html`, `Jellyfin.Xtream/Configuration/Web/XtreamCredentials.js`,
  new services under `Jellyfin.Xtream/Service/` (WARP runtime manager and plugin HTTP client provider),
  `Jellyfin.Xtream/PluginServiceRegistrator.cs`, `Jellyfin.Xtream/Client/XtreamClient.cs`,
  `Jellyfin.Xtream/Service/Restream.cs`, `Jellyfin.Xtream/Service/RecordingService.cs`,
  `Jellyfin.Xtream/Service/StreamService.cs`, `Jellyfin.Xtream/LiveTvService.cs`,
  `Jellyfin.Xtream/VodChannel.cs`, `Jellyfin.Xtream/SeriesChannel.cs`, `Jellyfin.Xtream/CatchupChannel.cs`,
  `Jellyfin.Xtream/Api/XtreamController.cs`, `Jellyfin.Xtream.Tests/**`, `README.md`, `build.yaml`,
  `Jellyfin.Xtream/Jellyfin.Xtream.csproj`, this plan
- Out of scope: host-wide VPN or WARP tunnel modes, change of DNS or system routes, provider IP allowlist
  behaviour, a user-configurable generic proxy URL (the switch is the only option), plugin identity, release
  of a new version beyond the mandatory component bump

## Design

- The plugin uses the open-source MIT-licensed client `usque` (pinned version `5.0.0`). The release archive
  for the host platform (linux-amd64, linux-arm64, windows-amd64) and its SHA-256 are pinned in code; the
  archive is downloaded directly (not through the proxy) on first enable, verified against the pinned hash,
  extracted below the plugin data folder and its MIT license file is kept. Unsupported platforms fail with a
  clear message.
- `usque register --accept-tos -c <config>` runs once when no `config.json` exists; the config holds device
  credentials and is created with owner-only permissions and never logged. The tunnel runs as
  `usque l4-socks -b 127.0.0.1 -p <port> -c <config>` (HTTP/3 over UDP); if the local proxy does not come up
  within a timeout, the plugin falls back to `usque socks --http2` (TCP) and reports the active mode in the
  status.
- A hosted service owns the usque child process for the whole Jellyfin lifetime: it starts when the server
  starts with `UseWarp` enabled, restarts the process with backoff when it exits or the periodic health
  check fails, stops the process on disable or shutdown, and exposes the state (disabled, downloading,
  registering, starting, ready with mode, error message) for the status endpoint and configuration page.
- A plugin-owned HTTP client provider builds the `SocketsHttpHandler` and `HttpClient` used for all provider
  traffic. Without WARP it is a plain handler; with WARP ready it uses `WebProxy("socks5://127.0.0.1:<port>")`.
  Server-wide clients (`NamedClient.Default`) and process-wide proxy settings are never modified. The client
  is rebuilt when the configuration changes.
- `XtreamClient`, `Restream`, `RecordingService`, the relay and image endpoints use the plugin-owned client.
- Full relay while `UseWarp` is enabled: `StreamService` returns plugin relay URLs instead of provider URLs
  for VOD, series and catch-up, and `ChannelInfo.ImageUrl` / VOD and series artwork URLs point at a plugin
  image proxy. The relay endpoints forward `GET`/`HEAD` requests, `Range`, `If-Range` and response headers
  (status, content type, content length, content range, ETag, last modified, redirects) using the
  plugin-owned client and support cancellation. The relay path uses an unguessable per-item token so Jellyfin
  clients and FFmpeg can fetch it without elevation and provider URLs or credentials are never exposed.
- No silent fallback: while `UseWarp` is enabled and the proxy is not ready, provider requests fail with a
  clear error and the configuration page shows the state. Direct connections are never used implicitly.
- Version bump `0.8.3.0` to `0.8.4.0` in `build.yaml` and `Jellyfin.Xtream/Jellyfin.Xtream.csproj`, changelog
  entry in `build.yaml`.

## Steps

- [ ] Validate the usque lifecycle and long-lived streaming through its SOCKS5 proxy with a standalone probe
  on the target environment (scratch tool, not committed) and record the outcome in this plan
- [ ] Configuration: `UseWarp` field (default `false`), checkbox on the credentials page with description and
  status display, `Xtream/WarpStatus` endpoint
- [ ] WARP runtime service: pinned download and hash verification, extraction and license retention, one-time
  registration, `l4-socks` with `socks --http2` fallback, process supervision with backoff, clean stop,
  status state machine, secrets kept out of logs
- [ ] Plugin HTTP client provider and migration of `XtreamClient`, `Restream` and `RecordingService` off
  `NamedClient.Default`
- [ ] Relay endpoints for VOD, series, catch-up and artwork; `StreamService`, channels and `LiveTvService`
  return relay URLs while WARP is enabled; no provider URL or credential reaches the client
- [ ] Error handling: no silent direct fallback while WARP is enabled, actionable error messages in logs and
  on the configuration page
- [ ] Tests: configuration default, proxy URI and client selection, platform asset mapping and hash
  verification against a local test archive, relay URL building, relay range/header forwarding with a stub
  handler, WARP state transitions
- [ ] Documentation: README section for the switch, requirements (outbound UDP 443 or automatic TCP
  fallback, Cloudflare terms, shared Cloudflare egress IP, provider compatibility) and limits
- [ ] Version bump and changelog entry
- [ ] Build, tests, plan-match check, independent subagent reviews and fix rounds, privacy scan of the diff
- [ ] Commit and update this plan

## Verification

- [ ] `dotnet build Jellyfin.Xtream.sln` succeeds with 0 warnings
- [ ] `dotnet test Jellyfin.Xtream.sln` passes
- [ ] Plan-match check: diff against this plan, nothing outside the declared scope
- [ ] Independent subagent review by two reviewers (one `deepseek-v4.1-flash`, one `glm-5.3-flash`), every
  reported bug fixed and re-reviewed; final verdict no bugs from both
- [ ] Scan the diff for personal data, credentials and paths outside the repository
- [ ] Manual verification against a real provider and real Jellyfin clients remains a user-run step and is
  reported as unverified until then

## Status

- [ ] in progress
- [ ] done
