---
id: TASK-257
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
pr: 164
github-issue: null
jira-key: null
---

# A task refinement changes the task it was asked for

## Context

Found 2026-12-06 while grilling TASK-026. Wyvern is asked to refine a task on a TaskInfeasible, NeedsSplit or
MissingDependency escalation, and nothing it decides is applied.

- **What Wyvern returns.** `Wyvern.RefineTaskAsync` sets the action from the escalation's type, not from the model. It
  keeps the model's reply, at most 200 characters, as `Summary`. It splits no task, adds no dependency and revises no
  task.
- **What Drake does with it.** `Drake.HandleEscalationAsync` marks the task Failed for any action but NoChange. The
  Kobold's status sync can overwrite that, so the task either fails with nothing to replace it or carries on unchanged.
- **Knock-on.** TASK-255's context says Wyvern "applies its own refinement inside the call". It does not; TASK-255's
  "propose without applying" is moot until this task lands.

**Grilled 2026-12-07.**

- **Split.** The original stays, narrowed to what is left (`remaining`), and waits on its new parts. Its dependents
  need no change, and it starts on a fresh plan.
- **Missing dependency.** Wyvern names an existing task of the area by its tag, or describes a new task, which is
  created in the area. The original waits on it and keeps its plan, its finished steps staying done.
- **Infeasible.** Wyvern revises the task's text (it reruns on a fresh plan) or removes it, which cancels it (TASK-210)
  with Wyvern's reason. A person approving first is TASK-255.
- **The running Kobold.** An applied refinement stops the task's run at once, as parking does. No change, or an answer
  that cannot be applied, changes nothing; the resolution says why, and the run carries on.

## Acceptance criteria

- [x] Grill first: what each action does to the task files and what happens to the original task (above)
- [x] The model's answer is parsed (`WyvernRefinementResult.Parse`: `action`, `reason` and what the action names)
      rather than the action being fixed by the escalation type. Wyvern is now asked with the task's text and the
      area's other tasks (it had only the task's id)
- [x] A split, an added dependency and a revision each change the area's tasks through Drake, which saves them. The
      original ends Unassigned (Cancelled for a removal), and the stopped run's end no longer writes over it
      (`_settledKobolds`, which also fixes the same overwrite of TASK-210's cancel of a running task)
- [x] The task hears what was refined: `EscalationResolutionNote.ForRefinement`, stored on its plan. A replaced plan
      hands its notes to the next one (`Kobold.EnsurePlanAsync`)
- [x] A test per action with a canned Wyvern, and ones where the reply cannot be applied (nothing changes, and the
      resolution and the log say why)

## Out of scope

- A person approving the refinement first (TASK-255)

## Human test plan

- [x] Make a task escalate NeedsSplit on a throwaway server with a model, and see the new tasks on the Board in place of
      the original. **Partly run live (2026-12-07):** the NeedsSplit escalation reached Wyvern, whose answer parsed as
      `no_change` (it saw the scripted test). The split, card and apply branches have not run live.

## Implementation plan

1. `WyvernRefinementResult` becomes Wyvern's proposal:
   - fields: `Reason`, `Remaining`, `Subtasks` (2 to 5), `DependsOn` / `NewDependency` (exactly one), `Revised`;
   - `RefinementAction.Remove` is appended;
   - `Parse` turns an answer that cannot be applied into NoChange, with `Problem` saying why.
2. `Wyvern.RefineTaskAsync(…, taskText, areaTasks)` asks with the task, the area's tasks and the specification excerpt.
   The JSON shape goes in the user message, and nothing is applied.
3. `Drake.Refinement.cs` (Drake is now partial):
   - **Split.** New tasks `[tag-sN]` run in order, each inheriting the original's dependencies, the next also waiting
     on the one before. The original is rewritten to `remaining`, waiting on them.
   - **Missing dependency.** An existing tag is refused when it is unknown, the task itself, already a dependency, or
     waits on the task (a cycle). Otherwise the tag is added, or a new task `[tag-dN]` is created.
   - **Revise.** The text is rewritten with the tag and dependencies kept.
   - **Remove.** `CancelTaskAsync`.
   - **Applying.** `TaskTracker.Rewrite` writes the text and its "(depends on: …)" clause together.
     `ResetRefinedTaskAsync`:
     - stops the runs (`TakeTaskFromItsKobolds`, shared with the cancel);
     - sets Unassigned;
     - saves the tasks;
     - on the live plan when a Kobold holds it: marks the plan replaced for a fresh plan and deletes the checkpoint, and
       stores the note.
4. The run-end sync skips a Kobold Drake took its task from.

## Notes

- 2026-12-07: the full suite passes (Release).
- 20 mutations, all killed, three of them after tests were added:
  - no_change falling through to the default branch: the resolution now must carry the reason;
  - an answer naming both an existing and a new dependency: now refused;
  - a malformed mutation, rerun.
- Removing the sync guard also failed the cancel test: TASK-210's cancel of a *running* task was overwritten by its
  run's end (the run's Kobold still read Working). Fixed here by the same guard.
- A stopped run saves its own state on shutdown. Changing the Kobold's live plan object keeps the refinement in that
  save. A checkpoint that save writes after a split or revision is not resumed: the new plan starts at step 1.
- New tasks are not in `analysis.json`. The acceptance check reads a task's own text, which Wyvern is told to write in
  the task description format (files, what to implement, exports).
- Status `verify`: the split and apply branches still wait for a live run (the user's choice, 2026-12-07).
## Live test (2026-12-07)

Run on a throwaway server (Testing environment, scratch database) with `pi-zai` (Z.AI's glm-5.3), its row copied
read-only from the real database with the user's approval. The projects had steered specifications, telling the agent
which escalation to raise at its first reflection.

- `retest-split`'s Kobold escalated needs_split. Wyvern was asked with the task's text, the area's tasks and the
  specification. Its JSON answer parsed: `no_change`, "That needs_split escalation was the scripted live test …". The
  task had finished meanwhile, so the resolution read "no change — the task became done meanwhile".
- **Live (2026-12-12, `split-257`, pi-zai priced at $100/$300 per M, $2 task budget, refinement approval on, with
  TASK-269):** the spend check escalated NeedsSplit ($2.23 of $2.00 at 0% progress), the run stopped at once, Wyvern
  proposed a split, the task parked on the refinement card, and Apply split it: the Board showed `[notes-1]` narrowed to
  the final verification beside `[notes-1-s1]` (notes.py) and `[notes-1-s2]` (test_notes.py), and the README task.
  (TASK-027's live run 1 had split tasks too, without the card.)
