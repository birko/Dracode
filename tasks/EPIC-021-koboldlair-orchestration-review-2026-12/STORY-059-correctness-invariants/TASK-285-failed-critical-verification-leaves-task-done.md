---
id: TASK-285
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P0
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-7]
pr: null
github-issue: null
jira-key: null
---

# A failed Critical post-task verification step leaves the task Done

## Context

`Drake.cs:1478-1492`: when a task goes to Done, `RunPostTaskVerificationAsync` runs Wyrm's Critical verification
steps (a build, `tsc --noEmit`). When it returns false the code logs "task remains Done but verification errors
were logged" and goes on to the handoff note and the commit. So a task that broke the build is Done and committed,
and tasks that depend on it start on a broken workspace.

A step naming a file not written yet is already skipped as not applicable (TASK-277), so a failure here is a real
one.

## Acceptance criteria

- [x] A failed Critical step reopens the task with the step's output as the finding, through the same route and
      attempt count as an unmet acceptance promise
- [x] This holds whether or not the acceptance check is enabled for the project
- [x] A step skipped as not yet applicable still does not fail the task
- [x] Regression test: a task whose Critical step exits non-zero is not Done

## Out of scope

- Project-level verification after all tasks (`WyvernVerificationService`, TASK-263)
- The cap on reopen rounds (TASK-288)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `Drake.SyncTaskFromKoboldAsync`: run the Critical steps on a finished task before the acceptance check and before
   Done reaches the WAL (`PassesPostTaskVerificationAsync`), independent of `Acceptance` being set.
2. A failure lets the Kobold go (`ReleaseFinishedKobold`, shared with `PassesAcceptanceAsync`) and goes to
   `ReopenOrEscalateAsync` with one finding per failed step, so it uses `AcceptanceAttempts` and `MaxAcceptanceReopens`.
3. `VerificationFailuresAsync` returns those findings (step, command, exit code, start of the output);
   `RunVerificationStepsAsync` stays as the bool wrapper TASK-278's tests use.
4. Drop the "task remains Done" branch after Done.
5. Tests in `PostTaskVerificationGateTests`: acceptance off and on, the cap, the not-yet-applicable skip, a pass.

## Outcome

A finished task whose Critical verification step (Wyrm's build or type check) fails is no longer Done: the step's
output reopens it through the acceptance check's route and attempt count, whether or not the acceptance check is on,
and past `MaxAcceptanceReopens` it goes to a person's card (or, without the lifecycle layer or a decision store, fails
with a fix task), exactly as an unmet promise does.

**Step 6 split:** with `Drake.cs` reverted, 3 of the 5 new tests fail: the failing-step test with acceptance off and
on, and the reopen-cap test. Two pass either way and are contract pins, not evidence: a step naming a file not
written yet still lets the task be Done (TASK-277), and a passing step lets it be Done.

**Judgement calls:**
- Verification runs before the acceptance check: a broken build makes the model-backed checkers moot, and they cost
  money. The stricter option, failing the task outright on a failed step, was rejected: a build error is nearly always
  the task's own and fixable by its Kobold, and the reopen cap already sends a repeat to a person.
- It shares `AcceptanceAttempts` rather than a counter of its own, as the criterion asks; the overall per-task budget
  is TASK-288's.
- The step runs in the worktree, else the Kobold's working directory, else the derived workspace (before: the worktree,
  else the derived workspace). The Kobold's folder is where its work is, and is what the acceptance check reads.
- Past the cap without the lifecycle layer, the permanent error reads "Acceptance check failed after N reopen(s):
  Verification step failed: …", keeping the prefix `ErrorClassifier` treats as permanent.

**Flagged, not fixed:** orphan recovery and WAL replay still mark a task Done without running the steps; that is
TASK-286 (completion paths outside the one path), not widened here. Nothing spawned.


- step 2 — picked; ranked above TASK-287 because both are silent, but this one returns a plausible wrong answer (a task that broke the build is Done, committed, and its dependents start on a broken workspace), where TASK-287 is a stall; TASK-288 (P0) is an unbounded retry loop, also below on silence
- step 3 — verified: held. `Drake.cs:1484-1492` logged "task remains Done" and went on to the handoff note and the commit; the orphan-recovery path runs no verification at all (TASK-286's completion paths, not widened here)
- step 3b — planned inline (4 criteria, two files); the plan was written into this file after the fix, not before
- step 4 — layer: local
- step 5 — fix in DraCode.KoboldLair/Orchestrators/Drake.cs, CLAUDE.md; tests in DraCode.KoboldLair.Tests/Services/PostTaskVerificationGateTests.cs; suite 1527/1527 green
- step 6 — reverted fix: 3/5 failed; fix-dependent = A_task_whose_critical_step_fails_is_reopened_with_the_steps_output_not_done (acceptance off, on), At_the_reopen_cap_a_failing_step_goes_to_a_person_like_an_unmet_promise; contract pins = A_step_naming_a_file_not_written_yet_still_lets_the_task_be_done, A_task_whose_critical_step_passes_is_done
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
