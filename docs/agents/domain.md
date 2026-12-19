# Domain docs

How the engineering skills read this repo's domain documentation. Single context: one glossary, one ADR folder.

## Before exploring, read these

- **[docs/glossary.md](../glossary.md)**: the domain language. This repo keeps it under `docs/`, not as `GLOSSARY.md` at
  the root; skills that look for `GLOSSARY.md` use this file instead.
- **`docs/adr/`**: decisions, once there are any. Read the ones that touch the area you work in.

If `docs/adr/` does not exist, proceed silently. `/domain-modeling` (reached through `/grill-with-docs`) creates ADRs when a
decision is actually made.

## Use the glossary's vocabulary

Name domain concepts in issue titles, proposals, test names and PRs with the glossary's terms, not synonyms. A concept that
is missing either is not this project's language (reconsider) or is a gap: add it to the glossary in the same PR.

## Flag ADR conflicts

If your output contradicts an ADR, say so explicitly instead of overriding it silently.
