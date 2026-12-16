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
- A `prepare` job reads `version` and `changelog` from `build.yaml` and decides whether to publish:
  for `release` events as before (skip prereleases); for `push`/manual runs only when the release
  `v<version>` does not exist yet. Existing releases are never overwritten: the check runs before the
  build and again before creating the release.
- The `build` job is the existing reusable Jellyfin build workflow, run only when publishing.
- The `upload` job prepares the md5/sha256 files and then either uploads to the release that triggered
  the run (release event) or creates the release `v<version>` at the pushed commit with the changelog and
  uploads the assets through the GitHub CLI (push/manual event). The GitHub token created release does not
  re-trigger the workflow, so no recursion.
- The `generate` job runs `Kevinjil/jellyfin-plugin-repo-action`, which reads every published release and
  its tag's `build.yaml` and regenerates `repository.json` with all versions sorted descending, so old
  versions (for example `0.8.2.0` for Jellyfin 10.11) stay in the repository next to new ones.
- A workflow-level `concurrency` group serialises publish runs.

## Steps

- [ ] Rework `.github/workflows/publish.yaml` with the `prepare`, `build`, `upload` and `generate` jobs
- [ ] Update `AGENTS.md`: releases are created automatically on a master push with a new version; existing
      tags and releases are never moved, overwritten or deleted
- [ ] Verify the workflow YAML and the version/changelog read logic locally
- [ ] Independent review by two subagents, commit, push

## Verification

- [ ] `python -c "import yaml; yaml.safe_load(open('.github/workflows/publish.yaml'))"` parses the workflow
- [ ] The version/changelog extraction prints `0.8.3.0` and the changelog lines for the current `build.yaml`
- [ ] Build and tests of the plugin are unaffected (`dotnet build`/`dotnet test` unchanged, no code touched)
- [ ] Independent subagent review (reviewers: `deepseek-v4.1-flash` and `glm-5.3-flash`)
- [ ] Scan the diff for personal data, credentials and paths outside the repository
- [ ] After the push: the `Publish Plugin` run creates `v0.8.3`, uploads the assets and `repository.json`
      lists both `0.8.2.0` and `0.8.3.0`

## Status

- [ ] in progress
- [ ] done
