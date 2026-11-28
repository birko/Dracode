---
id: TASK-232
parent: STORY-040
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-28
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The stale-handle test follows Birko TASK-942: a read waits for the table instead of answering empty

## Context

TASK-177's `SqliteJournalModeTests.On_the_rollback_journal_a_stale_pooled_handle_reads_an_existing_table_as_empty`
documented a Birko bug: on the rollback journal, a pooled handle whose schema predates a table read it as empty while
another connection held the write lock. Birko TASK-942 (Birko.Framework 227ec1e6, from `birko-framework-44`, the owner's
choice) fixes it: a read or count outside a transaction that hits "no such table" runs once more on an unpooled
connection, which loads the schema from the file and answers empty only if the table is missing there too. While the
lock is held it waits the busy timeout, then throws "database is locked" rather than answer empty. DraCode builds
against that source, so the test now times out (found in TASK-219's suite run).

## Acceptance criteria

- [x] The test asserts the fixed behaviour: a read started while the lock is held returns the rows once it is released,
      never an empty answer
- [x] The full suite passes again

## Human test plan

- [x] None beyond the suite: the behaviour is Birko's, covered there by StaleSchemaReadTests

## Implementation plan

The owner chose the form that checks the fix directly: release the lock after the read has started and expect the rows.

1. The test is renamed `On_the_rollback_journal_a_stale_pooled_handle_waits_for_the_table_instead_of_reading_it_as_empty`:
   the read starts on another thread while the write lock is held, is still waiting a second later, the lock is
   released, and it returns the row, well inside the busy timeout.
2. Red against Birko before TASK-942 (a worktree at 227ec1e6~1, built with `-p:BirkoSrc=`): the read had already
   answered after the second. Green against 227ec1e6, 3 of 3 runs alone.

## Notes

- 2026-11-28: done. Full suite 794 passed. DraCode main builds against Birko 227ec1e6 only once `birko-framework-44`
  pushes it.
