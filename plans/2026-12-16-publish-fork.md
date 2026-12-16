# Publish the fork

Date: 2026-12-16
Branches: master

## Goal

The fork publishes its own Jellyfin plugin repository at
`https://secas69.github.io/Jellyfin.Xtream/repository.json` and its first GitHub release.

## Scope

- Files/directories: `.github/workflows/publish.yaml`, `README.md`, `AGENTS.md`, `build.yaml`,
  `Jellyfin.Xtream/Jellyfin.Xtream.csproj`, `plans/2026-12-16-publish-fork.md`
- Repository settings: GitHub Pages from the `gh-pages` branch, repository Issues enabled (the README links
  the fork issue tracker), release `v0.8.2`
- Out of scope: code changes, `changelog.yaml` (inert upstream template config, not needed for a published
  release), `scan-codeql.yaml`

## Why a new version instead of v0.8.1

The fork inherited the upstream tag `v0.8.1`, which points at upstream's release-prep commit. For `release`
events GitHub takes the workflow from the tagged commit, so a `v0.8.1` release would run the old workflow
without `permissions: contents: write` and would not contain the fork changes. Published tags are not moved,
so the fork releases `v0.8.2` from `master` with a matching version bump (`0.8.1.0` -> `0.8.2.0`).

## Steps

- [x] Add explicit `permissions: contents: write` to `.github/workflows/publish.yaml` so the release asset
      upload and the `gh-pages` repository.json commit work with the repository's read-only default token
- [x] Enable GitHub Pages from the `gh-pages` branch for `Secas69/Jellyfin.Xtream` (done) and enable Issues
- [x] Bump the version to `0.8.2.0` in `build.yaml` and `Jellyfin.Xtream/Jellyfin.Xtream.csproj`
- [x] Document the fork plugin repository in `README.md`, restore the fork badges and update the release
      wording in `AGENTS.md` (releases are created manually, `publish.yaml` publishes them)
- [x] Commit and push to `master`
- [x] Fix `.github/workflows/publish.yaml`: GitHub delivers the `published` activity type for releases (and
      draft promotions) via API/UI; the `released` trigger never fired for release `v0.8.2` (verified in the
      repository events: only `published`). Switch the trigger to `published` and skip prereleases
- [x] Re-enable event-triggered Actions for the fork (`PUT actions/permissions enabled=true`); event triggers
      (push/release) did not fire in the fresh fork until then
- [x] Re-create the fork release `v0.8.2` and verify the `Publish Plugin` workflow run and its assets
- [x] Verify `https://secas69.github.io/Jellyfin.Xtream/repository.json` serves the fork release with a
      matching checksum

## Verification

- [x] `dotnet build Jellyfin.Xtream.sln -c Release` succeeds with 0 warnings
- [x] `Publish Plugin` workflow completes successfully (run 49867575927, build/upload/generate all success)
- [x] Release contains the plugin zip, md5 and sha256 assets; the zip holds `meta.json` and
      `Jellyfin.Xtream.dll` with FileVersion `0.8.2.0`
- [x] `repository.json` is served by GitHub Pages (HTTP 200) and lists version `0.8.2.0` with the fork
      release URL and a checksum matching the md5 asset
- [x] Plan-match check
- [x] Independent subagent review (reviewer: deepseek-v4.1-flash, verdict: no bugs after fixes, also for the
      `published` trigger fix)

## Status

- [ ] in progress
- [x] done
