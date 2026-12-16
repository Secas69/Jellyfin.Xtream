# Recording, restream hardening and connection limit

Date: 2026-12-16
Branches: master

## Goal

Add Live TV single-timer recording that survives provider cuts, harden the restream against provider
disconnects, and enforce the provider's concurrent stream limit across live viewing and recording.

## Scope

- Files/directories: `Jellyfin.Xtream/**` (new services, `LiveTvService.cs`, `Plugin.cs`,
  `PluginServiceRegistrator.cs`, `Configuration/**`, `Api/XtreamController.cs`), `Jellyfin.Xtream.Tests/**`,
  `README.md`, `plans/2026-12-16-recording-restream-limiter.md`
- Out of scope: XMLTV/EPG sources, dynamic channels, live search, image overrides, quality sources,
  series timers, version bump, release

## Source of the changes

Ported from `Octet83/Jellyfin.Xtream` (recording service, restream reconnect/pacing/trim hardening) and
`bhargavz/Jellyfin.Xtream` (upstream connection limiter). Changes are re-applied in this repository with the
Caledonian time-shift/quality-source branches removed and committed here; no foreign history is merged.

## Design

- Restream: reconnect the upstream on EOF while consumers exist (plain live keeps the media source URL, no
  URL factory and no pacing), scan MPEG-TS packets for the reconnect overlap trim on the plain live path too,
  resume at the consumer high-water mark with adaptive backoff, keep the reader fall-behind skip, raise the
  ring buffer to 64 MiB and add an optional `LiveStartupDelaySeconds` priming delay (default 0, no delay).
  Provider URLs in logs stay redacted (scheme/host/port only).
- Connection limit: `PluginConfiguration.MaxConcurrentStreams` (0 = use the provider `max_connections`
  cached by the provider test). `StreamLimiter` hands out slots; a restream holds its slot for its whole
  lifetime, including across upstream reconnects, and a recording holds a slot while it runs. Both release
  the slot when they end.
- Recording: `RecordingService` with JSON-persisted single timers, per-timer system timers, direct `.ts`
  capture into the configured Live TV recording path with reconnect on upstream cut and TS packet alignment,
  sidecar NFO, library refresh, finished timers removed. Series timers stay unsupported. Provider timezone
  no longer comes from the Caledonian settings; times are UTC/local.

## Steps

- [ ] Restream hardening: reconnect on upstream EOF, packet scan with video-clock overlap trim, adaptive
  backoff and high-water resume, reader fall-behind skip, 64 MiB buffer, optional priming delay
  (`LiveStartupDelaySeconds`, default 0) with a field in the Live TV configuration page
- [ ] Connection limiter: `StreamLimiter`, `ProviderConnectionLimit`, `UpstreamConnectionSlot`,
  `StreamLimitReachedException`, plugin wiring, provider test caching `max_connections`, slot for restream
  (kept across reconnects) and slot for recordings, `MaxConcurrentStreams` field in the credentials page
- [ ] Recording: `RecordingService` and `RecordingEntryPoint`, single-timer CRUD in `LiveTvService`, capture
  with reconnect, NFO, library refresh, timer persistence across restarts
- [ ] Tests for the limiter slot accounting and release, the recording name/timer persistence helpers and the
  restream clock helpers where they are pure
- [ ] Documentation: README section for recording and the new configuration fields
- [ ] Build and tests, plan-match check, independent review by two subagents, commit and push

## Verification

- [ ] `dotnet build Jellyfin.Xtream.sln -c Release` with the .NET 10 SDK succeeds with 0 warnings
- [ ] `dotnet test Jellyfin.Xtream.sln` passes
- [ ] Plan-match check: diff against this plan, nothing outside the declared scope
- [ ] Independent subagent review (reviewers: `deepseek-v4.1-flash` and `glm-5.3-flash`), all reported bugs
  fixed and re-reviewed until no bugs remain
- [ ] Scan the diff for personal data, credentials and paths outside the repository
- [ ] Runtime behaviour of restream reconnect and recording could not be tested against a real provider;
  reported as unverified

## Status

- [ ] in progress
- [ ] done
