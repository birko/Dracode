---
id: FEATURE-022
created: 2026-05-31
---

# DraCode.KoboldLair.Cli — single-file binary CLI client — Decisions

> Decision ledger for stakeholders. One state per row. Rows are never deleted.

## Decisions

| ID | Decision | State | Rationale | Date | By | → Tasks |
|----|----------|-------|-----------|------|----|---------|
| D1 | Ship a single-file `koboldlair` binary for Windows, Linux, and macOS (Intel + Apple Silicon) | approved | One artifact per platform, no install steps for developers | 2026-12-01 | owner | TASK-050 |
| D2 | Provide a full verb set: `do`, `run`, `chat`, `analyze`, `merge`, `status`, `stop`, `login`, `keys`, `projects` | approved | Covers ad-hoc runs, project work, planning chat, and account/key management from the terminal | 2026-12-01 | owner | TASK-052, TASK-053, TASK-054 |
| D3 | `do`/`run` spawn an ephemeral server child process; `chat`/`analyze` discover or spawn a daemon; `--server` forces a remote daemon with OAuth | approved | Zero-setup local use while still supporting shared/remote daemons | 2026-12-01 | owner | TASK-051, TASK-052 |
| D4 | Interactive UX: ASCII logo and status header for `chat` only, streaming token-by-token output, color-coded progress | approved | Friendly interactive experience without polluting scriptable command output | 2026-12-01 | owner | TASK-053 |
| D5 | First release distributes `dotnet publish` artifacts on a GitHub release; package managers deferred | approved | Fastest path to a usable download; ecosystem packaging can follow | 2026-12-01 | owner | TASK-050, TASK-243 |

**States:** proposed · approved · deferred · changed · removed.
Only `approved` and `changed` generate tasks.

## History log
- 2026-05-31 — feature created; decisions seeded from STORY-019 behaviour (verbs, daemon interaction, UX, distribution).
- 2026-12-01 — D1–D5 proposed → approved (owner), as written, when TASK-050 was picked
- 2026-12-01 — decomposed: D1 → TASK-050; D2 → TASK-052, TASK-053, TASK-054; D3 → TASK-051, TASK-052; D4 → TASK-053; D5 → TASK-050 (publish profiles) and TASK-243 (the GitHub release)
