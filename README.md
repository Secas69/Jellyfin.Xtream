# Jellyfin.Xtream
![GitHub Downloads (all assets, all releases)](https://img.shields.io/github/downloads/Secas69/Jellyfin.Xtream/total)
![GitHub Downloads (all assets, latest release)](https://img.shields.io/github/downloads/Secas69/Jellyfin.Xtream/latest/total)
![GitHub commits since latest release](https://img.shields.io/github/commits-since/Secas69/Jellyfin.Xtream/latest)
![Dynamic YAML Badge](https://img.shields.io/badge/dynamic/yaml?url=https%3A%2F%2Fraw.githubusercontent.com%2FSecas69%2FJellyfin.Xtream%2Frefs%2Fheads%2Fmaster%2Fbuild.yaml&query=targetAbi&label=Jellyfin%20ABI)
![Dynamic YAML Badge](https://img.shields.io/badge/dynamic/yaml?url=https%3A%2F%2Fraw.githubusercontent.com%2FSecas69%2FJellyfin.Xtream%2Frefs%2Fheads%2Fmaster%2Fbuild.yaml&query=framework&label=.NET%20framework)

The Jellyfin.Xtream plugin can be used to integrate the content provided by an [Xtream-compatible API](https://xtream-ui.org/api-xtreamui-xtreamcode/) in your [Jellyfin](https://jellyfin.org/) instance.

## About this fork

This repository is a fork of [Kevinjil/Jellyfin.Xtream](https://github.com/Kevinjil/Jellyfin.Xtream)
maintained at [Secas69/Jellyfin.Xtream](https://github.com/Secas69/Jellyfin.Xtream). The fork tracks upstream
`master` and currently adds no features on top of upstream; the only additions are the agent instructions in
[`AGENTS.md`](AGENTS.md), the task plans in [`plans/`](plans) and this documentation of the fork.

The fork publishes its own plugin repository at
[`https://secas69.github.io/Jellyfin.Xtream/repository.json`](https://secas69.github.io/Jellyfin.Xtream/repository.json).
Fork releases are built from the fork's `master` by the publish workflow.

## Installation

Install the plugin from one of the two plugin repositories below (both share the same plugin id, so add only
one of them) or build the fork from source.

### Fork plugin repository

1. Open your admin dashboard and navigate to `Plugins`.
1. Select the `Repositories` tab on the top of the page.
1. Click the `+` symbol to add a repository.
1. Enter `Jellyfin.Xtream (fork)` as the repository name.
1. Enter [`https://secas69.github.io/Jellyfin.Xtream/repository.json`](https://secas69.github.io/Jellyfin.Xtream/repository.json) as the repository url.
1. Click save.
1. Select the `Catalog` tab, under `Live TV` select `Jellyfin Xtream`, click `Install` and restart your
   Jellyfin server.

### Upstream plugin repository

The plugin can also be installed from the upstream plugin repository.
To add the repository, follow these steps:

1. Open your admin dashboard and navigate to `Plugins`.
1. Select the `Repositories` tab on the top of the page.
1. Click the `+` symbol to add a repository.
1. Enter `Jellyfin.Xtream` as the repository name.
1. Enter [`https://kevinjil.github.io/Jellyfin.Xtream/repository.json`](https://kevinjil.github.io/Jellyfin.Xtream/repository.json) as the repository url.
1. Click save.

To install or update the plugin, follow these steps:

1. Open your admin dashboard and navigate to `Plugins`.
1. Select the `Catalog` tab on the top of the page.
1. Under `Live TV`, select `Jellyfin Xtream`.
1. (Optional) Select the desired plugin version.
1. Click `Install`.
1. Restart your Jellyfin server to complete the installation.

### Building from source (fork)

1. Install the .NET 10 SDK (`10.0.x`).
2. Build the plugin in release configuration: `dotnet build Jellyfin.Xtream.sln -c Release`
3. Create a plugin folder in your Jellyfin data directory, for example `plugins/Jellyfin.Xtream`.
4. Copy `Jellyfin.Xtream/bin/Release/net10.0/Jellyfin.Xtream.dll` into that folder.
5. Restart your Jellyfin server to load the plugin.

The fork targets Jellyfin 12.4 (`targetAbi` `12.4.0.0`, `net10.0`).

## Configuration

The plugin requires connection information for an [Xtream-compatible API](https://xtream-ui.org/api-xtreamui-xtreamcode/).
The following credentials should be set correctly in the `Credentials` plugin configuration tab on the admin dashboard.

| Property        | Description                                                                                |
| --------------- | ------------------------------------------------------------------------------------------ |
| Base URL        | The URL of the API endpoint excluding the trailing slash, including protocol (http/https) |
| Username        | The username used to authenticate to the API                                               |
| Password        | The password used to authenticate to the API                                               |
| Request timeout | How long to wait for Xtream API responses before timing out, in seconds (10-300, default 90) |
| Max concurrent streams | Maximum number of concurrent upstream streams. 0 uses the provider's `max_connections` (unlimited when unknown), a positive value overrides it. Opening a channel that is already streaming shares its connection and does not count again |
| Route through Cloudflare WARP | Optional. Routes every connection to the Xtream provider through a plugin-managed Cloudflare WARP tunnel (see below) |

### Live TV

1. Open the `Live TV` configuration tab.
1. Select the categories, or individual channels within categories, you want to be available.
1. Click `Save` on the bottom of the page.
1. Optionally set `Live startup buffer (seconds)` (0-60, default 0). The restream fills its buffer for this many
   seconds before playback starts, creating a standing cushion that absorbs provider reconnects at the cost of
   starting that far behind the live edge. Live restreams reconnect automatically when the provider drops the
   upstream connection and trim the overlap the provider re-serves; they stop reconnecting after three
   consecutive barren reconnects that deliver only already-sent content.
1. Open the `TV Overrides` configuration tab.
1. Modify the channel numbers, names, and icons if desired.
1. Use the `EPG shift` hours/minutes fields when a channel's guide times are off by a fixed amount (for example
   `-1` hour). The shift moves the channel's guide and catch-up times and leaves the provider's own catch-up
   request untouched; an empty or `0` value keeps the times as reported.
1. Click `Save` on the bottom of the page.

### Video On-Demand

1. Open the `Video On-Demand` configuration tab.
1. Enable `Show this channel to users`.
1. Select the categories, or individual videos within categories, you want to be available.
1. Click `Save` on the bottom of the page.

### Series

1. Open the `Series` configuration tab.
1. Enable `Show this channel to users`.
1. Select the categories, or individual series within categories, you want to be available.
1. Click `Save` on the bottom of the page.

### TV Catchup
1. Open the `Live TV` configuration tab.
1. Enable `Show the catch-up channel to users`.
1. Click `Save` on the bottom of the page.

### Recording

Single (one-off) Live TV timers are supported; series timers are not. The plugin persists its timers in
`data/xtream/timers.json` and re-arms them when the server restarts.

Recordings are captured directly as `.ts` files into the recording path configured in the Jellyfin Live TV
DVR settings (falling back to `data/livetv/recordings` when no path is set) and are refreshed into the
recordings library when they finish. Each recording gets a sidecar `.nfo` with the title and locked metadata so
the library does not match the file name against movie databases.

When the provider cuts the upstream connection, the recording reconnects and continues in the same file,
realigning the file to MPEG-TS packet boundaries before appending. A recording holds one upstream connection
slot for as long as it runs and counts against the concurrent stream limit, just like live viewing. When the
limit is reached at the scheduled start, the plugin retries every 5 seconds for up to 5 minutes and then logs
an error and cancels the timer. Finished timers are removed automatically.

### Cloudflare WARP (optional)

Enable `Route provider traffic through Cloudflare WARP` on the `Credentials` tab to send all provider
traffic through Cloudflare WARP. The provider then sees a Cloudflare egress IP instead of the server's own
address. The switch is the only setting; the plugin manages the tunnel itself:

- On first enable it downloads the open-source MIT-licensed `usque` client (`5.0.0`, pinned and verified by
  SHA-256) from its GitHub release into `data/xtream/warp/`, registers a free Cloudflare WARP device
  (accepting Cloudflare's terms of service), and starts a local SOCKS5 proxy on `127.0.0.1` with a random
  free port. The device credentials are stored in `data/xtream/warp/config.json` with owner-only permissions
  on Linux; on Windows the file inherits the Jellyfin data directory permissions.
- It first tries `usque l4-socks` (MASQUE over HTTP/3, outbound UDP 443) and falls back to `usque socks --http2`
  (MASQUE over TCP 443) when the UDP path does not come up. The tunnel is supervised: a periodic health check
  restarts the client with backoff if it exits, and the tunnel stops when Jellyfin stops or the switch is turned
  off. The active mode and state are shown in the `WARP status` table.
- While enabled, every provider connection is made by the plugin through the local proxy: Xtream API and EPG
  calls, live restreams, recordings, and the streams and artwork of VOD, series and catch-up. The latter are
  handed to Jellyfin as encrypted relay URLs served by the plugin (`Xtream/Relay/...`), so players and FFmpeg
  do not connect to the provider directly and provider URLs or credentials never leave the server. HLS
  playlists (`.m3u8`) are rewritten by the relay so that variant playlists, segments, encryption keys and init
  maps are fetched through the relay as well. DASH manifests (`.mpd`) cannot be rewritten and are refused with
  an error while WARP routing is enabled instead of exposing provider URLs to the client.
- Relay URLs are unguessable capability links: they carry an encrypted payload and stay valid as long as the
  plugin key file `data/xtream/relay.key` exists (owner-only permissions on Linux; on Windows the file inherits
  the Jellyfin data directory permissions). Deleting that file invalidates every relay URL after the next
  plugin restart (the plugin creates a new key on that start).
- While enabled, provider requests fail with a clear error instead of silently falling back to a direct
  connection when the tunnel is not ready. Turning the switch off returns to direct connections; relay URLs
  already handed out keep working through the plugin.

Notes and limits:

- The feature needs outbound UDP 443 or TCP 443 and internet access to GitHub (first enable) and Cloudflare
  (registration). Supported hosts are Linux and Windows on x64 or arm64. The usque release only ships these
  binaries; other platforms report an unsupported error.
- Cloudflare WARP egress IPs are shared with other WARP users; providers with IP allowlists, geo rules or
  anti-VPN checks may block or rate-limit them. Cloudflare's terms of service apply and WARP is not designed as
  an anonymity or streaming service; Cloudflare may impose usage limits.
- The tunnel is a per-connection proxy, not a system VPN: only the plugin's provider traffic goes through WARP,
  while all other Jellyfin traffic stays on the host's normal connection.
- Deleting `data/xtream/warp/` removes the downloaded client and the device registration; the next enable
  registers a new device.

## Known problems

### Loss of confidentiality

Jellyfin publishes the remote paths in the API and in the default user interface.
As the Xtream format for remote paths includes the username and password, anyone that can access the library will have access to your credentials.
Use this plugin with caution on shared servers.

## Troubleshooting

Make sure you have correctly configured your [Jellyfin networking](https://jellyfin.org/docs/general/networking/):

1. Open your admin dashboard and navigate to `Networking`.
2. Correctly configure your `Published server URIs`.
   For example: `all=https://jellyfin.example.com`

## Issues

Report bugs that come from this fork in the [fork issue tracker](https://github.com/Secas69/Jellyfin.Xtream/issues).
Bugs that also occur with an upstream release belong in the [upstream issue tracker](https://github.com/Kevinjil/Jellyfin.Xtream/issues).
