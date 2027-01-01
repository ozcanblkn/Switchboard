# 1. Channels are JSON files in a folder

Date: 2027-01-01. Status: accepted.

## Context

Integration engines usually keep channel definitions in their own database and offer export and import. Teams then keep exports in git by hand, if at all, and the running engine drifts from what was reviewed. Rolling back a bad change means finding the right export.

## Decision

The configuration folder is the source of truth: `channels/*.json`, `templates/*.js`, `lookups/*.csv`. The engine reads it at start and watches it for changes. The console writes to the same files.

JSON was chosen over YAML because it has one way to write each thing, every editor validates it, and .NET parses it without extra dependencies. Comments and trailing commas are allowed, because people annotate interfaces.

## Consequences

- Changes are reviewed as pull requests and deployed by copying a folder, or by pointing the engine at a git checkout.
- The file name must equal the channel id, so one id cannot be defined twice.
- Two writers (the console and a git pull) can race. The last write wins, and the change shows in git, which is acceptable for a tool operated by a small team.
- Secrets must not be in these files; they are referenced with `${env:NAME}`.
