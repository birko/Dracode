---
id: TASK-298
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-29]
pr: 214
github-issue: null
jira-key: null
---

# select_agent keeps its result in one process-wide field, so two selections at once can swap

## Context

`SelectAgentTool` (`Agents/Tools/SelectAgentTool.cs:108`) stores the chosen type in a static dictionary.
`WyrmRunner.GetRecommendationAsync` (`Orchestrators/WyrmRunner.cs:194`) calls `ClearSelection()`, runs the
delegator, then `GetLastSelection()`. The lock makes each access safe, not the sequence: two calls at once (two
tasks through `WyrmService`, `DraCode.KoboldLair.Server/Services/WyrmService.cs:198`) can read each other's result
or clear it. The planner had the same defect and got a per-run capture in TASK-195; `ReflectionTool` in TASK-120.

Which callers reach this path during a normal project run was not traced; `WyrmService` is the confirmed one.

## Acceptance criteria

- [x] The selection is held per run (the capture pattern of `CreateImplementationPlanTool.Capture()`), with no
      static state
- [x] Test: two selections run concurrently each get their own type
- [x] The callers of `GetRecommendationAsync` are listed in the task's notes

## Out of scope

- The delegator's tool set (TASK-281)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `SelectAgentTool`: replace the static `_lastSelection` dictionary, `GetLastSelection` and `ClearSelection` with
   `SelectionCapture` (`AgentType`, `Reasoning`, `Task`) held in an `AsyncLocal`, opened by `SelectAgentTool.Capture()`
   and restored on `Dispose`, as `CreateImplementationPlanTool.Capture()` does. A selection made outside any capture is
   answered as before and kept nowhere.
2. `WyrmRunner.RunAsync` and `GetRecommendationAsync`: open a capture around the delegator's run and read the
   selection from it.
3. Tests (`DraCode.KoboldLair.Tests/Agents/SelectAgentCaptureTests.cs`): two `WyrmAgent` runs on scripted providers,
   held so both are mid-run together, each read its own type; a selection outside a capture reaches no capture; a
   nested capture does not see the outer one's selection.
4. Callers of `GetRecommendationAsync` listed under Notes.

## Notes

Callers of `WyrmRunner.GetRecommendationAsync`: `WyrmService` (`DraCode.KoboldLair.Server/Services/WyrmService.cs:198`,
one call per task sent over `/wyvern`; two sockets, or one socket sending two tasks, run it concurrently). Nothing else
calls it. `WyrmRunner.RunAsync` (and `RunMultipleAsync`, which calls it in sequence) shared the same static state and
has no caller in the solution; it is fixed the same way.

## Outcome

**The fix.** `select_agent` no longer writes its choice into one dictionary shared by the whole server. The run that
asks for a choice opens `SelectAgentTool.Capture()`, and the tool writes into that run's capture (an `AsyncLocal`,
as `CreateImplementationPlanTool` holds its plan). `WyrmRunner.GetRecommendationAsync` and `RunAsync` read the
choice from their own capture, so two tasks sent over `/wyvern` at once can no longer swap or clear each other's
agent type. `GetLastSelection` and `ClearSelection` are gone; nothing else called them.

**Step 6, the mutation proof** (`SelectAgentCaptureTests`, 3 tests):
- The tool writes to the most recently opened capture, process-wide (the defect): 2/3 failed —
  `Two_delegators_running_at_once_each_get_their_own_selection` and
  `A_nested_capture_takes_the_selection_and_the_outer_one_is_current_again_after_it`.
- `Dispose` does not restore the outer capture: 1/3 failed — the nested-capture test.
- `A_run_that_selects_nothing_reads_no_selection_while_another_run_selects` passed under both: a **contract pin, not
  evidence** (with its start order the last-opened capture is the selecting run's, so the mutation writes to the
  right place). `WyrmDelegatorToolsTests` (TASK-281) are pins too.
- Full suite: 1595/1596. The one failure, `ReopenedPlanTests.A_debounced_save_after_a_flush_is_still_written`,
  touches nothing changed here, took 6 s against its 2 s window, and passed 3/3 runs alone → TASK-323.

**Judgement calls.**
- A selection made with no capture open is answered as before and kept nowhere, rather than throwing: the tool's
  reply to the model stays the same, and the only readers are the runner's two methods, which always open one.
- `WyrmRunner.RunAsync` has no caller in the solution; it shared the same static state, so it was fixed rather than
  left on an API that no longer exists.

**Flagged, not fixed.** The runner's two methods are covered by the build, not by a test: they build the delegator
through `KoboldLairAgentFactory` from a provider name, which has no seam for a scripted model (the same gap TASK-284
recorded for the Kobold factory). The tests drive `WyrmAgent` and the tool directly. The seam → TASK-324 (filed 2026-12-18). The flaky plan-save test →
TASK-323.

## Progress log

- step 2 — picked; ranked above TASK-295 because a swapped selection is a silent wrong answer (a task runs as another task's agent type) where a truncated run ends visibly, and the fix is local and self-contained (TASK-294 and TASK-296 lie mostly in Birko.AI)
- step 3 — verified: held. The static dictionary is cleared, written and read under three separate locks, so two concurrent runs can read or clear each other's selection; callers traced (Notes)
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Agents/Tools/SelectAgentTool.cs, Orchestrators/WyrmRunner.cs; tests in DraCode.KoboldLair.Tests/Agents/SelectAgentCaptureTests.cs; 6/6 targeted green
- step 6 — mutations: process-wide capture 2/3 failed, no restore 1/3 failed; fix-dependent = the concurrent-runs and nested-capture tests; contract pins = the selects-nothing test, WyrmDelegatorToolsTests; full suite 1595/1596, the failure unrelated → TASK-323
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
