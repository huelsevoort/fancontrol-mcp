# Issue tracker: GitHub

Issues and specs for this repo live as GitHub issues in `huelsevoort/fancontrol-mcp`. Use the `gh` CLI for all operations.
Every issue follows [CONTRIBUTING.md](../../CONTRIBUTING.md) and ends with a line naming the assistant and model that wrote it.

## Conventions

- **Create an issue**: `gh issue create --title "..." --body "..."`. Use a heredoc for multi-line bodies. Add the
  `needs-triage` label unless the maintainer asked for the issue (then the matching `ready-for-*` label).
- **Read an issue**: `gh issue view <number> --json number,title,body,labels,comments`.
- **List issues**: `gh issue list --state open --json number,title,body,labels,comments` with `--label` and `--state` filters.
- **Sub-issue of a parent**: `gh issue create --parent <parent> ...` or `gh issue edit <parent> --add-sub-issue <child>`
  (`gh` 2.94+). Without sub-issues, put `Part of #<parent>` at the top of the child body.
- **Blocking**: GitHub's native issue dependencies: `gh issue create --blocked-by <n>,<n> ...` or
  `gh issue edit <child> --add-blocked-by <blocker>` (`gh` 2.94+). Fallback: a `Blocked by: #<n>` line at the top of the
  child body. A ticket is unblocked when every blocker is closed.
- **Comment**: `gh issue comment <number> --body "..."`.
- **Labels**: `gh issue edit <number> --add-label "..."` / `--remove-label "..."`. Roles: [triage-labels.md](triage-labels.md).
- **Close**: comment with the reason first, then `gh issue close <number>`.

File issues only into this repo, never into `mattpocock/skills`.

## Pull requests as a triage surface

**PRs as a request surface: no.** _(Set to `yes` if external PRs should go through triage like issues.)_

## When a skill says "publish to the issue tracker"

Create a GitHub issue.

## When a skill says "fetch the relevant ticket"

Read it with `gh issue view` as above.
