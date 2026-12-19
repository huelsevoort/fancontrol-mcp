# Agent notes

FanControl plugin (C#, .NET 10, one DLL without dependencies) that runs an MCP server inside FanControl.
Build, tests and source layout: [docs/development.md](docs/development.md).

## Keeping docs maintainable

- **Single source of truth.** Each fact lives in one file; everywhere else links to it. Commands live in
  [docs/development.md](docs/development.md), settings in [docs/configuration.md](docs/configuration.md), tools in
  [docs/tools.md](docs/tools.md), supported FanControl versions in the README's compatibility table. A behaviour change
  updates that one place in the same PR.
- **The code is the reference.** Docs carry what the code cannot tell: the reason for a choice, a gotcha, a safety rule.
  Point to the file (e.g. `Wizard/SensorClassifier.cs`) for thresholds and details that change with it.
- **Domain language.** Use the terms in [docs/glossary.md](docs/glossary.md) in code, docs, issues and PRs. A new concept
  gets its entry in the same PR.
- **Prune.** A line that no longer matches the code is removed or fixed in the PR that made it stale. Keep this file short.

## Issues and pull requests

Before you write an issue or a PR, read [CONTRIBUTING.md](CONTRIBUTING.md) and check your result against it.

A PR body follows [.github/pull_request_template.md](.github/pull_request_template.md): Summary, Evidence, Merge Danger, AI use.
GitHub pre-fills it only in the browser; text passed with `gh pr create --body` or `--body-file` replaces it, so write that
text in the template's shape. Which changes count as one-way doors here is listed in CONTRIBUTING.md. After a larger change
during review, rewrite the body so it describes the PR as it is now.

Every issue, PR and comment you write says that an AI wrote it: the PR's AI use section, elsewhere a closing line naming
the assistant and model.

A PR needs the `ci` check green before it can merge into `main`. Run `tools/test-compat.ps1` locally first
([Development](docs/development.md)).

## Agent skills

Set up for [Matt Pocock's skills](https://github.com/mattpocock/skills): `grill-with-docs` before a larger change, `to-spec`
and `to-tickets` to publish the plan, `pr` for the PR body.

### Issue tracker

GitHub Issues in this repo, through `gh`. See `docs/agents/issue-tracker.md`.

### Triage labels

The five default labels (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See
`docs/agents/triage-labels.md`.

### Domain docs

Single context: `docs/glossary.md` and `docs/adr/`. See `docs/agents/domain.md`.
