---
id: TASK-267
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

# A task reopened by its checks does not act on what they found

## Context

Seen in both lifecycle-on live runs (2026-12-09):

- todo-cli: a stale docstring, named in round 2, was still there in round 3.
- todo-cli-2: the CLI never caught the `ValueError` that `storage.load_todos` raises. The intent checker named the fix
  three times, down to the lines (todo.py:35, 50, 74); each reopen's Kobold left it, and the task went to a person's card.

A reopen appends the findings to the task's text and revises the plan through the WrongApproach route, keeping finished
steps. The resumed Kobold works from the revised plan; whether that plan (and the Kobold's first prompt) carries the
findings as work to do is the question. A reopen that does not lead to the fix spends two rounds of model calls and ends
on a card.

## Acceptance criteria

- [x] A reopened task's next run is given its findings as the first thing to fix (in the revised plan, the prompt, or both)
- [x] The revised plan holds a step for each finding, or the reopen states why not (it does: the revision always did; it was lost)
- [x] Tests reproduce a reopen and show the findings reach the resumed run
- [x] A live run in which a reopened task fixes what it was reopened for

## Human test plan

- [x] In a lifecycle-on live run, a task reopened for a named bug fixes it in its next round (2026-12-10, below)

## Implementation plan

**Cause** (found from the live run's plan file and log, then reproduced on the scratch daemon): the revision was made and
lost. The plan of a reopened task's next run was the finished one ("Resuming from step 9/8"), which it "completed" after
one model call. In `KoboldPlanService`:

- a Kobold's run ends with `FlushPlanAsync`, which stopped the plan's save queue and left it in place, so the revision,
  saved debounced right after, went into a dead queue and was never written;
- the queue wrote the first plan queued, not the latest;
- a load read the file while a newer plan waited in the queue;
- and every Drake built its own file-only plan service, so the SQLite store (written at once, read first) was unused.

Decided in the grill (2026-12-10): the queue-aware service plus the shared SQLite store; never resume past the end.

1. `KoboldPlanService`: `LoadPlanAsync` returns a queued plan first (`PlanSaveQueue.Pending`, from request/written
   counters); `SavePlanAsync` supersedes a queued older copy (`Supersede`; the queue's own writes go through `SaveNowAsync`);
   `FlushPlanAsync` retires its queue; the drain loops only consume wake-ups; the SQLite write comes after the filename
   and time are set.
2. Drake saves a WrongApproach revision at once (`SavePlanAsync`).
3. `DrakeFactory.PlanService`, set in Program.cs to the server's singleton (with `SqlPlanRepository`).
4. `Kobold.RunPlanStepsAsync`: a position past the end or on a finished step starts at the first open step; resumed with
   an unheard revision note, the message is "Your plan was revised (see above). Continue from step n of m: <title>".
5. Found in the live check, both older than this task and both undoing a reopened run's work:
   - the reasoning monitor counted "no step progress" from the plan's latest completion, so a run resumed a day later
     was escalated nine seconds in ("No step progress for 1094 minutes"); it now counts from the later of that and the
     run's start (`ReasoningMonitorService.LastProgress`);
   - a WrongApproach revision applied after a three-minute planner call replaced the steps wholesale, losing a step the
     run finished meanwhile; such a revision is now dropped ("a step finished while its plan was being revised"), as
     TASK-182 drops one when the whole task finished.

## Notes

- Tests: `ReopenedPlanTests` (9), `TaskAcceptanceGateTests` (+1, the live sequence), `PlanCoherenceTests` (+1, the shared
  service), `ReopenedPlanTests` (+1, the monitor). Suite: .NET 1393/1393.
- Existing plans stay in their files and load from there (SQLite is read first, then the file); their next save writes both.
- Mutations: 15 + 2, all killed after three more tests; one equivalent (Supersede's own "is anything pending" check) was
  removed.
- **Live check** (2026-12-10, scratch daemon, the todo-cli-2 CLI task that had failed four rounds on the same finding):
  the person's rejection reopened it; the revision was kept (12 steps, "Resuming from step 9/12" where it read 9/8) and
  stored in SQLite. The old monitor bug then undid two rounds of work, so steps 5 above were added and deployed; the next
  run resumed at its first open step, two stale escalations were dropped by the new guard, and the plan completed. The
  checkers then found the `ValueError` handled (`main` catches it and prints it through `render.error`): the finding the
  task was reopened for, four rounds running, is fixed. Its one new finding is real and different (the new test asserts
  a message prefix the code does not print, a leftover of a step the old monitor's revision discarded); the task had no
  reopens left, so it waits on a card, as designed.
