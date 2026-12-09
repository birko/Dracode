---
id: TASK-266
parent: STORY-053
feature: FEATURE-078
status: done
priority: P1
assignee: agent
created: 2026-12-09
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A stale comment never blocks a task: advisory findings, and every checker in one pass

## Context

Found in the lifecycle-on live run (2026-12-09, project todo-cli). One task's three acceptance rounds each surfaced a
different checker's findings, because the checkers stop at the first one that reports anything (TASK-217):

1. intent: "extra" (a rendering module nobody asked for), so the Kobold removed it;
2. a finding plus a checker that could not run;
3. comments: "stale" (`src/__init__.py`'s docstring still named the rendering removed in round 1).
   The same finding had already come back in round 2: the Kobold was told and still left the one-line docstring, so a
   better reopen note alone is not enough.

A second task of the same run (the pytest suite) did the same on "redundant" comments only (`# A path that has never
been written to.` above `assert not data_path.exists()`), three rounds and a card: both of the run's two cards came from
comment findings.

After `MaxAcceptanceReopens` (2), the third went to a person (TASK-222), and the card held all five tasks that depend on
it: a stale docstring stopped the whole project. Three causes:

- every finding weighs the same: a stale comment uses up a reopen and reaches a person like a missing feature;
- findings surface one checker per round, so each round fixes one layer and finds the next;
- a fix (removing a file) left a comment stale, and nothing told the Kobold to keep docs and comments in step.

## Acceptance criteria

- [x] Advisory findings (comments only; conventions stay blocking) never reopen a task, never use an
      attempt and never reach a person: the task is Done and they are filed together as one low-priority fix task
- [x] After a failed round, every checker runs and the reopen carries all their findings at once
- [x] The reopen note tells the Kobold to keep comments and docs consistent with what it changes or removes
- [x] On the last attempt, only advisory findings left means Done plus a fix task, never a card
- [x] Tests reproduce the todo-cli sequence and show the task Done after its round-2 fix

## Human test plan

- [x] A lifecycle-on live run in which no task waits on a person for a comment finding (2026-12-09, todo-cli-2, below)

## Implementation plan

Decided in the grill (2026-12-09): comments only are advisory; one Low-priority fix task; beside blocking findings they
ride in the reopen note as optional; every checker runs every time.

1. `ITaskChecker.Advisory` (default false; `CommentChecker` true). `TaskCheckRunner` runs every checker and keeps
   advisory findings apart (`TaskCheckReport.Advisory`); `AcceptanceResult.Advisory` carries them, never in `Passed`.
2. Drake: a passing task with advisory findings files one fix task of kind `advisory` at Low priority
   (`FileAdvisoryFindingsAsync`; an advisory fix task's own findings are only logged), worded "Tidy what the checks noted
   on … (advisory; the task itself is done)". A finished fix task reruns only a Failed task, so the Done one stays done.
3. A reopen note (`ReopenAdvice`): advisory findings as "Also, if it is easy (not required)", and always "Keep comments and
   docs consistent with what you change or remove." (also on a person's rejection).
4. A review card lists them under "Noted, not blocking", and never names that checker as passed.
5. Found in the live run: an advisory fix task was reopened with "Target file todos.json is missing" (the data file the
   app writes, quoted by the finding), since the acceptance check reads every path of a task's text as a promise. An
   advisory fix task now quotes the tidied task after `TaskAcceptanceService.TidiedTaskMarker`, and is held only to that
   task's files still being there: no paths from its findings, no exports, no prose (all of which already passed). One
   without the marker promises nothing. Other fix kinds read their text as before.
6. The checkers' log line counts advisory findings too.
7. Also found live: the intent checker, given an advisory fix task, read the tidied task's description (and a stale reopen
   note) as its requirements and found "missing" what a comment fix never touches; one more failure would have raised a
   card. Advisory fix tasks skip the checkers: their own check (the tidied task's files) is all that holds them.

## Notes

- FEATURE-078 D32 records the decision; D30 now holds literally.
- A task parked for a person's review files no advisory fix task: the card shows the notes instead.
- Tests: `TaskCheckerTests` (+3, one rewritten), `TaskAcceptanceGateTests` (+6). Suite: .NET 1378/1378. Mutations: 15, all killed, then 6 more for step 5 (one equivalent: cutting at the marker's start instead of its end, which holds no path); the "checked
  and held" list's one survivor led to the card's "Noted, not blocking" section.
- **Live run** (2026-12-09, todo-cli-2, the same specification as the run that found this): the storage task that took
  three rounds and a card before was Done after one reopen, and two tasks passed with comment findings, each filed as a
  Low-priority advisory fix task; no task waited on a person for a comment finding. Two holes found and fixed on the way
  (steps 5 and 7); both fix tasks then passed. The one card of the run came from a real intent finding (the CLI never
  caught the store's ValueError, named with its lines three times), which is the check doing its job, and which the
  Kobold failed to fix on each reopen: filed as TASK-267.
