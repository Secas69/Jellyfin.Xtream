# Jellyfin 12.4 target and provider compatibility fixes

Date: 2026-12-16
Branches: master

## Goal

Move the fork to Jellyfin 12.4 (`.NET 10`) and land the provider-compatibility fixes plus the small
isolated fixes that were selected from upstream pull requests and sibling forks.

## Scope

- Files/directories: `Jellyfin.Xtream/**`, `Jellyfin.Xtream.Tests/**` (new), `Jellyfin.Xtream.sln`,
  `build.yaml`, `jellyfin.ruleset`, `.github/workflows/{build,publish,scan-codeql,test}.yaml`, `README.md`,
  `AGENTS.md`, `plans/2026-12-16-jellyfin12-compat-fixes.md`
- Out of scope: recording, restream hardening, XMLTV/EPG sources, dynamic channels, image overrides,
  concurrent-stream limiter, version bump, release, upstream merge

## Source of the changes

Selected from the fork research of 2026-12-16: upstream PRs 303 and 302, the shared compatibility fix chain
of the forks `kprinssu`, `vandernorth` and `bhargavz`, the Jellyfin 12 retarget of `kprinssu` and
`elijahvaline`, plus single commits from `magicaussie`, `Leandroglez39`, `bhargavz` and `farmatenl`.
Changes are re-applied in this repository and committed here; no foreign history is merged.

## Steps

- [x] Retarget to Jellyfin 12.4 / .NET 10: `net10.0` in the csproj and in the CI workflows, Jellyfin
      packages `12.4.0`, `build.yaml` `targetAbi: 12.4.0.0` and `framework: net10.0`, `CA1873` as `Info`
      in `jellyfin.ruleset`, `Newtonsoft.Json` `13.0.4`; keep the plugin `guid` and version `0.8.2.0`
- [x] Jellyfin 12 media sources: leave the media source id of VOD, episode and catch-up sources unset so
      Jellyfin assigns the item id, keep the live TV source id for restream sharing, and stamp channel
      media items with a fixed `MediaSourceRevision` modification date
- [x] Provider compatibility chain: `SafeDateTimeConverter` for `releasedate`, tolerant JSON parsing for
      non-object and malformed members, stable `DataVersion` from the serialized configuration, episode
      grouping by reported season with stored-key fallback, dropping and counting unusable Xtream ids,
      null-safe cast and genre lists
- [x] Test project `Jellyfin.Xtream.Tests` (xUnit, `net10.0`, `IsPublishable=false`) covering the provider
      compatibility fixes, wired into `Jellyfin.Xtream.sln` and `InternalsVisibleTo`
- [x] Accept non-numeric EPG programme ids by hashing the raw id text (upstream PR 303)
- [x] Nullable `EpisodeRunTime`, multiple audio streams per item, and `LiveTvService.GetChannelStream`
- [x] Configurable Xtream request timeout (clamped server-side) and category de-duplication in the config UI
- [x] Retry transient Xtream HTTP errors (502/503/504) and queue the refresh task when cancelling fails
- [x] Config UI: clear tables before repopulating and replace stacked event listeners with property handlers
- [x] Guide de-duplication for repeated channel and programme ids and per-channel EPG time shift
- [x] Category search plus select/deselect all on the Live TV, VOD and Series config pages
- [x] Documentation: `README.md` build instructions and `AGENTS.md` build target, test project and CI facts
- [x] Build and tests, plan-match check, independent review by two subagents, commit

## Deviation from the plan

- The category search toolbar is implemented directly in `Configuration/Web/Xtream.js`; the helper copy
  `categoryToolbar.js` and the Node test file of the source fork were not taken because CI runs no Node tests.
- The video placeholder media stream is still emitted while audio media streams are only emitted when audio
  metadata exists, so a provider without audio metadata no longer yields a phantom audio stream.
- `EpgInfo.Id` stays a 32-bit FNV-1a hash for non-numeric ids; collisions within one channel are caught by the
  guide de-duplication instead of changing the GUID layout.
- The version stays `0.8.2.0` (no version bump without an explicit request); a bump is needed before publishing,
  because `DataVersion` derives from the assembly version and the configuration hash.

## Verification

- [x] `dotnet build Jellyfin.Xtream.sln -c Release` with the .NET 10 SDK succeeds with 0 warnings
- [x] `dotnet test Jellyfin.Xtream.sln` passes
- [x] Plan-match check: diff against this plan, nothing outside the declared scope
- [x] Independent subagent review (reviewers: `deepseek-v4.1-flash` and `glm-5.3-flash`, four rounds), all
      reported bugs fixed and re-reviewed; final verdict: no bugs from both reviewers
- [x] Scan the diff for personal data, credentials and paths outside the repository

## Status

- [x] in progress
- [x] done
