# Adapt documentation to the fork

Date: 2026-12-16
Branches: master

## Goal

The README describes the fork (Secas69/Jellyfin.Xtream) instead of only upstream (Kevinjil/Jellyfin.Xtream),
and explains how to install and build the fork.

## Scope

- Files/directories: `README.md`, `plans/2026-12-16-fork-documentation.md`
- Out of scope: `.github/ISSUE_TEMPLATE/*` (no upstream references), `AGENTS.md`, workflows, `gh-pages` branch,
  upstream plugin repository metadata (`build.yaml` `owner`/`guid` stay unchanged)

## Steps

- [x] Add a fork notice at the top of `README.md` (upstream, fork repository, current state of the fork)
- [x] Point the `build.yaml` badges at `Secas69/Jellyfin.Xtream`; remove the release/download badges because
      the fork has no releases yet and those badges would render as broken
- [x] Clarify installation: upstream plugin repository for upstream releases, build from source for fork code
- [x] Add a "Building from source" section (verified with `dotnet build Jellyfin.Xtream.sln -c Release`,
      output `Jellyfin.Xtream/bin/Release/net9.0/Jellyfin.Xtream.dll`)
- [x] Add an issue reporting note (fork issues here, upstream issues upstream)

## Verification

- [x] `dotnet build Jellyfin.Xtream.sln -c Release` succeeds with 0 warnings
- [x] Badge URLs and links resolve
- [x] Plan-match check
- [x] Independent subagent review (reviewer: deepseek-v4.1-flash, verdict: no bugs)

## Status

- [ ] in progress
- [x] done
