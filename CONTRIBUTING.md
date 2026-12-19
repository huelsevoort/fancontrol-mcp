# Contributing: issues and pull requests

Issues and PRs are welcome, and most of them will be written with an AI assistant. That is fine, but it shifts the work: generating
text is cheap, checking it is not. So the bar is high, and it is the same whether a human or a model wrote it. **You are responsible
for every line you submit**, including the parts your assistant wrote. Anything that does not meet the points below is closed
without discussion; it can be reopened once it does.

**If you use an AI assistant**, give it this file together with your request, and ask it to check the result against it before
you submit. Read the result yourself before you post it.

## Before you open anything

- Search [open and closed issues](https://github.com/huelsevoort/fancontrol-mcp/issues?q=is%3Aissue) and PRs first. Add to an
  existing one instead of opening a duplicate.
- Check the [compatibility table](README.md#compatibility). An unsupported FanControl version is not a bug, but a "new FanControl
  version broke X" report with `engineError` is very useful.
- Security problems (anything that lets someone other than the local user change fans): open a
  [private security advisory](https://github.com/huelsevoort/fancontrol-mcp/security/advisories/new), not a public issue.
- Problems with FanControl itself go to FanControl, problems with an AI client (Claude, Codex, Cursor …) to that client.

## Issues

One problem or one request per issue. Required for bug reports:

| What | How to get it |
|---|---|
| Plugin version, FanControl version, edition and mode (desktop / service) | `get_status`; FanControl's *About* |
| `engineAttached` and `engineError` | `get_status` |
| AI client and version, model | the client's *About* / settings |
| Changed settings | `Plugins\FanControl.MCP.json`, **with `authToken` removed** |
| Exact steps to reproduce, from a fresh start | numbered; tool names and the arguments that were sent |
| Expected vs. actual result | the exact tool response or error text, not a paraphrase |
| Hardware, only if relevant | mainboard, sensor chip, GPU, cooler |

Rules that save us the most time:

- **Facts first, interpretation second, clearly separated.** Paste real output. Mark every guess about the cause as a guess
  ("I suspect …"). A confident but wrong root cause costs more than no root cause.
- **No invented details.** If you or your assistant do not know a version, a file path, a field name or a line of code, write
  "unknown". Do not let a model fill gaps with plausible text. Code references must point to the real file and line in this repo.
- **Short.** Leave out summaries of the README, praise, apologies, "I hope this helps" and restated context. If the issue is
  longer than one screen, cut it, and put long logs in a collapsed `<details>` block.
- **Reproduce it once more yourself** before posting. Say whether it happens every time or only sometimes.
- **Feature requests** describe the problem you have and why the current tools do not solve it, before proposing a solution.
  Say whether it needs FanControl internals (see [What uses which API](docs/how-it-works.md#what-uses-which-api)); those are expensive to
  maintain across FanControl updates.

## Pull requests

**Open an issue first** for anything larger than a small fix, and wait until the approach is agreed. Unsolicited large PRs, especially
refactors, renames, reformatting or "cleanups", are closed. With an assistant that has Matt Pocock's skills, `grill-with-docs` is a
good way to sharpen the approach first; it uses the [glossary](docs/glossary.md) and the files in [docs/agents/](docs/agents/).

`main` is protected: every change goes through a PR, and the `ci` check (build against FanControl V257, SmokeTest and start test on
the oldest and newest tested FanControl) must pass. `tools/test-compat.ps1` runs the same check locally, see [Development](docs/development.md).

Requirements:

- **One concern per PR**, as small as possible. No unrelated changes, no drive-by reformatting, no new dependencies (the plugin is
  one DLL without dependencies, and stays that way).
- **Builds without warnings** (`dotnet build -c Release`) and **`dotnet run --project tests/SmokeTest` passes**. New behaviour
  comes with a test in `tests/SmokeTest`; a fix comes with a test that failed before it.
- **Tested against a real FanControl** for anything that touches the engine, tools or the HTTP server: name the FanControl version
  and mode, and paste the output of the SmokeTest run against `http://127.0.0.1:48620/mcp` (with `--write` if it changes writes).
  See [Development](docs/development.md). "Should work" or "tested by the AI" is not testing.
- **Safety is not negotiable.** No change may make it easier to stop or slow fans by accident or from outside: keep the loopback
  bind, `Origin` check, token, read-only mode, minimum floor, temperature guard, restore points and "nothing is saved until
  `save_config`". A PR that weakens any of these needs an explicit discussion in its issue first.
- **Changes to the built-in guide** (`src/FanControl.MCP/Guides/`) or wizard thresholds need sources (datasheets, manufacturer
  docs, measurements with numbers). Add them to `docs/research/`. Model knowledge without a source is not a source.
- **Docs move with the code**: update the README (compatibility table) and `docs/` (tools in `docs/tools.md`, settings in `docs/configuration.md`, wizard in `docs/setup-wizard.md` …) in the same PR.
- **Code you understand.** Be ready to explain any line. Match the existing style; do not add comments that only restate the code,
  and remove generated scaffolding, dead code and TODOs.

PR description: use [the template](.github/pull_request_template.md), which GitHub pre-fills. Its shape follows Matt Pocock's
[`pr` skill](https://github.com/mattpocock/skills/tree/main/skills/engineering/pr); an assistant with that skill writes it on its
own, any other assistant gets it from [AGENTS.md](AGENTS.md). The shape is a strong recommendation, not a hard rule, but every PR
answers all four points:

1. **Summary**: start here, no preamble. Link the issue (`Fixes #123`) and show the change as the smallest view that makes it
   clear (a diff sketch, call tree, file tree, pseudocode or Mermaid diagram), with a few sentences around it.
2. **Evidence**: a before and an after. The exact SmokeTest command, FanControl version and mode, and its output; a tool response
   or screenshot for visible changes. "Tests pass" alone is a claim, not evidence.
3. **Merge Danger**: the **door** (two-way: cheap to roll back; one-way: hard to undo) and the **blast radius** in one word.
   One-way doors in this repo: anything that changes what is written to the user's FanControl config; the format of files the
   plugin reads back (profile, restore points, settings, measurement CSV); changed setting defaults; removed or renamed tools,
   arguments or result fields (assistants and prompts rely on them); anything touching the safety list above. Docs, analyzer
   wording and new optional arguments are usually two-way.
4. **AI use**: which assistant and model was used, and for what (code, tests, text). This is not held against you; it tells the
   reviewer where to look harder.
