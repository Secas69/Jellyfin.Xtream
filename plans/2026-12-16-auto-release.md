# Automatic plugin releases on master push

Date: 2026-12-16
Branches: master

## Goal

A push to `master` with a version in `build.yaml` that has no release yet creates the tag `v<version>`,
the GitHub release with the `changelog` from `build.yaml`, uploads the plugin assets and regenerates
`repository.json`, without ever modifying or deleting existing tags, releases or repository entries.

## Scope

- Files/directories: `.github/workflows/publish.yaml`, `AGENTS.md`, `plans/2026-12-16-auto-release.md`
- Out of scope: plugin code, version bump, `.github/workflows/changelog.yaml` (inert upstream template)

## Design

- `publish.yaml` gains a `push: branches: [master]` trigger next to `release: published` and
  `workflow_dispatch`.
- A `prepare` job reads the version and the tag from `build.yaml` and decides whether to publish: for
  `release` events only when the release is not a prerelease and its tag matches the tag from `build.yaml`;
  for `push`/manual runs on `master` only when the release `v<version>` is missing, has fewer than the
  three expected assets (archive, md5, sha256) or the tag is missing. Lookup errors and a non-master ref
  abort or skip instead of publishing. Existing releases are never overwritten: the check runs before the
  build and again before creating the release.
- The `build` job is the existing reusable Jellyfin build workflow, run only when publishing.
- The tag drops the trailing `.0` of the four-part version (`0.8.3.0` -> `v0.8.3`, matching `v0.8.2`).
- The `upload` job prepares the md5/sha256 files, writes the changelog from `build.yaml`, creates the
  release `v<version>` at the pushed commit when it is missing (push/manual event) and uploads only the
  asset files that are still missing, for both the automatic and the release event path, so an existing
  release only ever gets completed, never replaced. The GitHub token created release does not re-trigger
  the workflow, so no recursion.
- The `generate` job runs `Kevinjil/jellyfin-plugin-repo-action`, which reads every published release and
  its tag's `build.yaml` and regenerates `repository.json` with all versions sorted descending, so old
  versions (for example `0.8.2.0` for Jellyfin 10.11) stay in the repository next to new ones.
- A workflow-level `concurrency` group serialises publish runs; a push that arrives while an older run is
  still pending supersedes that pending run (the newer version contains its commits).

## Steps

- [x] Rework `.github/workflows/publish.yaml` with the `prepare`, `build`, `upload` and `generate` jobs
- [x] Update `AGENTS.md`: releases are created automatically on a master push with a new version; existing
      tags and releases are never moved, overwritten or deleted
- [x] Verify the workflow YAML and the version/changelog read logic locally
- [x] Independent review by two subagents
- [x] Commit and push

## Verification

- [x] `python -c "import yaml; yaml.safe_load(open('.github/workflows/publish.yaml'))"` parses the workflow
- [x] The version/changelog extraction prints `0.8.3.0` and the changelog lines for the current `build.yaml`
- [x] Build and tests of the plugin are unaffected (`dotnet build`/`dotnet test` unchanged, no code touched)
- [x] Independent subagent review (reviewers: `deepseek-v4.1-flash` and `glm-5.3-flash`, four rounds)
- [ ] Scan the diff for personal data, credentials and paths outside the repository
- [x] After the push: the `Publish Plugin` run creates `v0.8.3`, uploads the assets and `repository.json`
      lists both `0.8.2.0` and `0.8.3.0` (run 49915847787 succeeded, v0.8.3 has md5/sha256/zip, the
      plugin repository lists 0.8.3.0 for 12.4.0.0 next to 0.8.2.0 for 10.11.0.0 and v0.8.2 is untouched)

## Status

- [ ] in progress
- [x] done
