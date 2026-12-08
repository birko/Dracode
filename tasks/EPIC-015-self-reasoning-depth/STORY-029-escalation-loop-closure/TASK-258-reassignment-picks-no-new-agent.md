---
id: TASK-258
parent: STORY-029
feature: FEATURE-032
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-06
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: 165
github-issue: null
jira-key: null
---

# A WrongAgentType escalation hands the task to a different agent type

## Context

Found 2026-12-06 while grilling TASK-026. On a WrongAgentType escalation, `Drake.HandleEscalationAsync` sets the task
to Unassigned with no agent. Nothing else changes.

- **No new agent type is picked.** The reset passes `null` as the agent, and `TaskTracker.UpdateTask` changes the agent
  only when given one, so `AssignedAgent` stays as it was and the same type runs the task again (corrected
  2026-12-07: it does not fall back to "coding").
- **The old plan is reused.** The next run reuses the task's old plan and conversation checkpoint, so it resumes the
  attempt that escalated.
- **The reset is overwritten.** The running Kobold's status sync can overwrite the Unassigned.

FEATURE-032 D4 (brief the new agent on what the previous one tried) depends on this. TASK-026 closed the loop for plan
revision only.

**Grilled 2026-12-07.**

- **Who picks.** The Kobold may name a type in its `reflect` call (`suggested_agent_type`). Without a usable one (none,
  unknown, or already tried), Wyvern chooses from the valid types not yet tried. If Wyvern names nothing usable,
  `coding` takes the task, unless it was tried too.
- **What the new agent starts from.** A fresh plan and no old conversation. It is briefed through TASK-026's note: the
  earlier type, the steps it finished, the files those steps wrote, and its blocker. The workspace files stay.
- **Repeats.** The types tried are kept on the task and never picked again. After two reassignments, the next
  wrong-type escalation goes to a person: an agent type as the answer runs the task as that type, and "Handle it
  automatically" picks one without a second card. With no type left, the task fails (with a fix task where the project
  files them).

## Acceptance criteria

- [x] Grill first (above)
- [x] The task's next run is a different agent type than the one that escalated (`AssignedAgent` is set to the new
      type), and the old conversation checkpoint is deleted, the plan replaced
- [x] The new agent is briefed on what the previous one tried and why it escalated (FEATURE-032 D4):
      `EscalationResolutionNote.ForReassignment`, carried into the new plan (TASK-257's hand-over)
- [x] The reset survives the escalating Kobold's status sync (`TakeTaskFromItsKobolds`, TASK-257)
- [x] Tests for each point: `TaskReassignmentTests` (14)

## Out of scope

- Changing how Wyrm picks an agent type for a new task

## Human test plan

- [x] Make a task escalate WrongAgentType on a throwaway server with a model, and see the task rerun with another agent
      type whose first prompt names the earlier attempt. Done live (2026-12-07): see "Live test" below.

## Implementation plan

1. Birko TASK-1073 (asked of the Birko session, pushed 2026-12-07 at 0e99804e): `EscalationAlert.SuggestedAgentType`.
   The reflect tool's new `suggested_agent_type` fills it on a wrong_agent_type escalation only.
2. `TaskRecord.TriedAgentTypes` is stored in the task JSON and in `TaskEntity.TriedAgentTypesJson`; the column is added
   to an older table at startup.
3. `Drake.Reassignment.cs`:
   - `ReassignEscalatedTaskAsync` replaces the old reset, with the cap of `MaxReassignments` = 2. Over the cap, the
     escalation goes to a person through `TryRouteToHumanAsync`, the question naming the types tried. An explicit
     disposition (the person's "Handle it automatically", a timeout) skips the cap, and may act on the parked task.
   - `ChooseAgentTypeAsync` tries the suggestion, then `Wyvern.ChooseAgentTypeAsync`, then `coding`.
   - `ReassignToAsync`: stops the runs, records the old type, sets the new one, replaces the plan with the briefing,
     and deletes the checkpoint.
   - `FailUnassignableAsync`: when no type is left, the task fails, with a fix task of kind `reassignment`.
   - `ApplyChosenAgentTypeAsync`: a person's answer naming a valid agent type.

## Notes

- 2026-12-07: the full suite passes (Release).
- `EscalationToHumanTests`' timed-out test pinned the old resolution wording; it now checks the new outcome
  ("Reassigned from csharp to coding").
- 19 mutations, all killed, among them putting the old bug back (the reset passing `null`), which fails 9 tests.
- A person's answer on a wrong-type card given while no Drake holds the task (`DrakeFactory`'s store fallback) is
  recorded but does not reassign. The next wrong-type escalation reads the tried types as before.
- Status `done` after the live test.
## Live test (2026-12-07)

Run on a throwaway server (Testing environment, scratch database) with `pi-zai` (Z.AI's glm-5.3), its row copied
read-only from the real database with the user's approval. The projects had steered specifications, telling the agent
which escalation to raise at its first reflection.

- `steer-agent`'s `html` Kobold escalated wrong_agent_type, suggesting `html`. That was the type it ran as, so Wyvern
  chose `javascript` ("Reassigned from html to javascript (chosen by Wyvern: …)").
- The new plan carried the briefing ("This task was handed to you, a javascript agent …, after a html agent escalated
  … It finished: Step 1. Files it wrote: index.html …").
- The `javascript` agent's reflection said the escalation "was already raised and resolved earlier; continuing the task
  normally", and the task finished.
