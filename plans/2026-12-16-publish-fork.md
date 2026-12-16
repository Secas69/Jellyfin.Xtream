# Publish the fork

Date: 2026-12-16
Branches: master

## Goal

The fork publishes its own Jellyfin plugin repository at
`https://secas69.github.io/Jellyfin.Xtream/repository.json` and its first GitHub release.

## Scope

- Files/directories: `.github/workflows/publish.yaml`, `README.md`, `AGENTS.md`,
  `plans/2026-12-16-publish-fork.md`
- Repository settings: GitHub Pages from the `gh-pages` branch, release `v0.8.1`
- Out of scope: `changelog.yaml` (inert upstream template config, not needed for a published release),
  `scan-codeql.yaml`, code changes, version bump in `build.yaml`

## Steps

- [ ] Add explicit `permissions: contents: write` to `.github/workflows/publish.yaml` so the release asset
      upload and the `gh-pages` repository.json commit work with the repository's read-only default token
- [ ] Enable GitHub Pages from the `gh-pages` branch for `Secas69/Jellyfin.Xtream`
- [ ] Document the fork plugin repository in `README.md`, restore the fork badges and update the release
      wording in `AGENTS.md`
- [ ] Commit and push to `master`
- [ ] Publish release `v0.8.1` and verify the `Publish Plugin` workflow run and its assets
- [ ] Verify `https://secas69.github.io/Jellyfin.Xtream/repository.json` serves the fork release with a
      matching checksum

## Verification

- [ ] `Publish Plugin` workflow completes successfully
- [ ] Release contains the plugin zip, md5 and sha256 assets
- [ ] `repository.json` is served by GitHub Pages and points at the fork release
- [ ] Plan-match check
- [ ] Independent subagent review (reviewer, verdict)

## Status

- [ ] in progress
- [ ] done
