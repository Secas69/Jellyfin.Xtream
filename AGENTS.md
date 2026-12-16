# AGENTS.md

Binding instructions for AI coding agents working in this repository. Read this file before changing
anything. An explicit instruction from the user overrides these rules; everything else here applies.

## What this repository is

- A fork of [Kevinjil/Jellyfin.Xtream](https://github.com/Kevinjil/Jellyfin.Xtream), a Jellyfin plugin that
  integrates Live IPTV, Video On-Demand and Series from an Xtream-compatible API into a Jellyfin instance.
- Branches: `master` is the default and only maintained branch. There is no `dev` branch; the fork tracks
  upstream `master` and adds its own commits on top.
- The README describes installation and configuration. Keep it in sync with reality when behavior or
  configuration changes.
- Project layout:
  - `Jellyfin.Xtream/Plugin.cs`, `Jellyfin.Xtream/PluginServiceRegistrator.cs` - plugin entry point,
    dependency injection registration and web configuration pages.
  - `Jellyfin.Xtream/Client/` - Xtream API client (`XtreamClient`, `IXtreamClient`, `ConnectionInfo`),
    Newtonsoft.Json converters and the API models in `Client/Models/`.
  - `Jellyfin.Xtream/Api/` - `XtreamController` REST endpoints and response models used by the
    configuration UI.
  - `Jellyfin.Xtream/Configuration/` - `PluginConfiguration`, `ChannelOverrides` and the web configuration
    UI in `Configuration/Web/` (`.html`, `.js`, `.css` embedded resources).
  - `Jellyfin.Xtream/Service/` - `StreamService`, `Restream`, `TaskService`, `ParsedName` and stream
    helpers.
  - `Jellyfin.Xtream/LiveTvService.cs`, `CatchupChannel.cs`, `VodChannel.cs`, `SeriesChannel.cs` - Jellyfin
    Live TV, catch-up, VOD and series channel implementations.
  - `Jellyfin.Xtream/Providers/XtreamVodProvider.cs` - VOD media provider.
  - `build.yaml` - plugin metadata (`name`, `guid`, `version`, `targetAbi`, `framework`, `artifacts`).
  - `jellyfin.ruleset` - code analysis rule overrides.

## Hard rules

### 1. Never commit personal data or paths outside the repository

- No personal data in code, comments, docs, plans, tests, fixtures, commit messages, branch names or PRs:
  no real names, private email addresses, phone numbers, addresses, GPS/location data, device serials,
  tokens, API keys, passwords or other credentials.
- Xtream credentials (base URL, username, password, account details) are runtime configuration only; they
  are never written to code, tests, logs, docs or commits. Use placeholders such as `<xtream-host>`.
- No paths outside this repository: no absolute paths from a local machine (drive letters, home
  directories, workspace or scratch directories), no temp files or downloaded archives. Use repo-relative
  paths or placeholders.
- Public GitHub handles and repository names that are already part of the README or source attribution
  (e.g. `Kevinjil`) are not personal data and may be used.
- Scan `git diff` for these patterns before every commit.

### 2. Plan first and commit the plan

- Every task, no matter how small, starts with a plan in `plans/YYYY-MM-DD-<short-topic>.md`. Include: goal,
  scope (files/directories touched and what is out of scope), steps as a checklist, verification (build,
  analyzers, plan-match check and independent subagent review) and status.
- Commit the plan before implementing (`plan: <topic>`). A plan-only commit contains no code and needs no
  code review.
- Plans follow the same privacy rule as commits: no personal data and no paths outside the repository
  (see rule 1).
- Never edit or delete a plan written by someone else - another agent, another task or a human. Each task
  writes its own plan file; only the author of that plan updates it.
- Update the plan checklist and status as work lands. If the work has to differ from the plan, update the
  plan first and state why.

### 3. Check the work against the plan before every commit

- Diff the work against the plan: every step done, nothing outside the declared scope, verification
  criteria met.
- If work and plan disagree, either fix the work or amend the plan with the reason. Never commit a
  mismatching state silently.

### 4. Mandatory independent review before any commit or pull request

- Every code change must be reviewed by at least one independent subagent (not the one that wrote the
  change) before it is committed or a PR is opened. Documentation changes follow the same flow when they
  change rules, README or build/CI docs.
- Give the reviewer the plan, the full diff and the test/lint results. Record the reviewer and verdict in
  the plan.
- Fix every reported bug and have the fix reviewed again. As long as any reviewer reports unresolved
  bugs, do not commit and do not open a PR. Only a clean "no bugs" verdict unlocks the commit/PR.
- Run the relevant tests and lint locally before asking for review; do not outsource catching broken code
  to the reviewer.

## Branches, upstream and releases

- Do not rewrite published history, force-push or delete branches/tags without an explicit user request.
- New work goes to `master` unless the user says otherwise. Keep fork commits small and focused so they
  can be carried forward when upstream changes land.
- Upstream is [Kevinjil/Jellyfin.Xtream](https://github.com/Kevinjil/Jellyfin.Xtream) (`master`). Never
  rebase published fork commits; update by merging upstream `master`.
- Do not change the plugin identity: `guid` in `build.yaml` identifies the plugin in Jellyfin installations
  and must stay unchanged.
- Version, `targetAbi`, `framework` and the Jellyfin package versions (`Jellyfin.Controller`,
  `Jellyfin.Model`) must stay consistent between `build.yaml` and `Jellyfin.Xtream/Jellyfin.Xtream.csproj`.
  Every change that lands on `master` bumps the version automatically: increment the third component by one
  (for example `0.8.2.0` -> `0.8.3.0`) in `build.yaml` (`version`) and in
  `Jellyfin.Xtream/Jellyfin.Xtream.csproj` (`AssemblyVersion` and `FileVersion`) in the same commit, and add
  the change to the `changelog` block in `build.yaml`. Bumps of the first or second component (for example
  `0.8.x` -> `0.9.0.0` or `1.0.0.0`) are not automatic and need an explicit user request. Releases can
  also be created by hand; a release created by hand triggers the same publish flow through the
  `release: published` event.
  A release tag uses the version from `build.yaml` and the csproj with a trailing `.0` dropped
  (e.g. `v0.8.2` for `0.8.2.0`). Publishing is automatic: a push to `master` whose version has no tag or
  release yet creates the tag, the GitHub release with the `changelog` from `build.yaml`, uploads the
  release assets and regenerates `repository.json` on the `gh-pages` branch, which lists every published
  release (see `.github/workflows/publish.yaml`) and is served by GitHub Pages at
  https://secas69.github.io/Jellyfin.Xtream/repository.json. Existing tags and releases are never moved,
  overwritten or deleted; a push whose version already has a release skips the publish run (the CI build
  and test workflows still run). A push that arrives while an older publish run is still pending is
  superseded by the newer version, which also applies to a hand-created release whose publish run is still
  pending; re-run the publish workflow for that release. A release with missing assets is completed with
  only the missing files. This needs GitHub Pages enabled from `gh-pages` and the workflow
  `contents: write` permission.
- Do not add NuGet dependencies casually; prefer the standard library and the existing packages
  (`Jellyfin.Controller`, `Jellyfin.Model`, `Newtonsoft.Json`). Any new dependency must be compatible with
  GPL-3.0.
- Licences: this project is GPL-3.0 (`LICENSE`). Keep the copyright headers in C# source files intact.
- A push to `master` publishes the version in `build.yaml` automatically, so only push a version that is
  meant to be released.

## Tests, lint and build

- Build: `dotnet build Jellyfin.Xtream.sln` (.NET 10, SDK 10.0.x, target `net10.0`, Jellyfin packages
  `12.4.0`). `TreatWarningsAsErrors` is enabled and analyzers run with `AnalysisMode=AllEnabledByDefault`
  (plus StyleCop.Analyzers, SerilogAnalyzer, SmartAnalyzers.MultithreadingAnalyzer and the
  `jellyfin.ruleset` overrides), so a clean build with zero warnings is the minimum bar.
- Tests: `dotnet test Jellyfin.Xtream.sln` runs the xUnit project `Jellyfin.Xtream.Tests` (target `net10.0`,
  `IsPublishable=false` so the test assembly stays out of the release artifact).
- CI is `.github/workflows/build.yaml` (dotnet 10.0.x, `dotnet-target: net10.0`) and `.github/workflows/test.yaml`
  (dotnet 10.0.x), both calling the reusable `jellyfin/jellyfin-meta-plugins` workflows on pushes and pull
  requests to `master`; both skip pushes and pull requests that only touch `**/*.md`.
  `.github/workflows/scan-codeql.yaml` runs CodeQL on every push and pull request, and
  `.github/workflows/changelog.yaml` runs on pushes to `master` to maintain release drafts.
- Configuration web assets in `Jellyfin.Xtream/Configuration/Web/` are embedded resources (glob
  `Configuration\Web\**` in the `.csproj`); adding a file there is picked up automatically.
- Do not commit generated artifacts, caches, logs, build output (`bin/`, `obj/`, `artifacts/`) or stray
  temp files.

## Code and commit style

- C# / .NET 10 with nullable enabled, file-scoped namespaces, 4-space indentation, formatting rules in
  `.editorconfig`. YAML and XML use 2-space indentation. Web assets in `Configuration/Web/` follow the
  existing 2-space style and line endings of the surrounding files.
- Follow the analyzer rules in `jellyfin.ruleset` and `.editorconfig`; keep XML documentation comments
  clean (`GenerateDocumentationFile` is enabled).
- Keep fork code consistent with the surrounding style; do not reformat unrelated files.
- Repository files, comments, docs and commit messages are in English.
- Commit messages: `<area>: <imperative summary>`, then a body explaining what and why. Examples of areas:
  `client:`, `api:`, `config:`, `livetv:`, `vod:`, `series:`, `service:`, `docs:`, `ci:`, `plan:`,
  `README:`.
- AI-assisted commits add an `Assisted-by: <tool/model>` trailer.
- No AI-generated images, diagrams or videos in issues or PRs - if a picture is needed, make a Paint sketch
  instead.
- Never commit generated artifacts, caches, logs, build output or stray temp files.
- Documentation: update the README when installation, configuration or behavior changes.
- Report honestly: mark anything you did not run or verify as unverified. Never claim tests passed if they
  were not run.
