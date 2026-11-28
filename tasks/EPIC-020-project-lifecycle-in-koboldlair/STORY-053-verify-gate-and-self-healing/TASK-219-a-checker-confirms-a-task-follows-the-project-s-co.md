---
id: TASK-219
parent: STORY-053
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-217, TASK-215]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A checker confirms a task follows the project's conventions

## Context

FEATURE-078 D8. Checks a task's changes against the conventions Wyrm recorded (TASK-215).

Decisions: FEATURE-078 D8.

## Acceptance criteria

- [x] The checker reports each convention a change breaks, naming the convention

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] A change against a recorded convention is held with a finding naming it

## Implementation plan

Decided with the owner 2026-11-28 (recommended answers):
- **Order:** cost 25, after correctness (20) and before comments (30): a bug outranks a rule.
- **Records:** conventions (`CONV-n`) and hard-to-reverse choices (`DEC-n`); vocabulary is not a rule on code.

Steps:
1. Red: `ConventionsCheckerTests` — findings name their record; the material holds the active conventions and
   choices, not terms or retired records; nothing recorded passes without a model call; order; no model cannot run.
2. `Services/Checks/ConventionsChecker.cs`: `ConventionsChecker(providerFor, projectFolderFor)` reading
   `ProjectConventions`, and `ConventionsCheckerAgent` (findings `convention` / `decision`, the record's id first).
3. Program.cs registers it between correctness and comments, the project folder from the project repository.
4. CLAUDE.md.

## Notes

- 2026-11-28: done. Full suite: 793 of 794 passed. The one failure, `SqliteJournalModeTests.On_the_rollback_journal_a_stale_pooled_handle_reads_an_existing_table_as_empty`
  ("database is locked" after 30 s, alone too), comes from `birko-framework-44`'s uncommitted Birko SQLite connector
  changes, which DraCode compiles against (Birko.Data.SQL.SqLite/Database/Connectors/SqLiteConnector.cs and the abstract
  connectors); it passed on every run before them, and this change touches no SQLite code. Reported to them: intended,
  Birko TASK-942 (not yet committed) fixes the very bug the test documents. On the rollback journal a read outside a
  transaction that hits "no such table" retries on an unpooled connection, which waits out the busy timeout while the test
  holds its lock. The test is to be updated once Birko commits: assert the read no longer answers empty (release the
  lock and expect the rows, or keep it with a short busy timeout and expect SqliteException 5).
- Human test, a scratch harness: a real Drake with the intent, correctness, conventions and comment checkers on the live
  model, the project's records saying Python names are snake_case. A correct `formatPrice(cents)` passed intent and
  correctness and was held by the conventions check: "CONV-1: Python function and variable names use snake_case … rename
  it to format_price", citing prices.py line 4. The same code as `format_price` got 0 findings.
