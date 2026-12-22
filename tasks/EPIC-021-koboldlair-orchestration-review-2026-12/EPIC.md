---
id: EPIC-021
status: in-progress
created: 2026-12-15
owner: ai
affects: [DraCode.KoboldLair, DraCode.KoboldLair.Server]
kind: review-intake
source: code-review — 2026-12-15 KoboldLair orchestration review (commit 29706be; in conversation, read-only)
---

# KoboldLair orchestration review 2026-12

## Area of concern

code-review — 2026-12-15 KoboldLair orchestration review (commit 29706be; in conversation, read-only). The question
was whether the pipeline (Dragon → Wyrm → Wyvern → Drake → Kobold planner → Kobold) can be trusted to work on a
defined project unattended, whether its prompts are sound, and whether its agents and large classes should be split.

What was read: every agent prompt in `DraCode.KoboldLair/Agents/`, the supervisor side (`Orchestrators/Drake*.cs`,
`Factories/`, `Models/Tasks/TaskTracker.cs`, the Server's background services) and the worker side
(`Models/Agents/Kobold*.cs`, the plan tools, `Services/KoboldPlanService.cs`, Birko.AI's agent loop and file tools).
Nothing was run. 46 findings: 44 filed as 32 tasks, 2 routed to a feature decision, none dropped.

The verdict: the person's side (parking, decisions, holds, the question chain) is careful; the gaps are that Done can
be recorded without evidence, several recovery loops have no cap, and a blocked area stalls silently.

Line numbers in the tasks are as read at commit 29706be and are approximate. A finding marked "plausible" in a task
was suspected from reading, not traced end to end: reproduce it first.

Several fixes land in Birko.Framework (`C:\Source\Birko\Framework`, its own task tree). Each such task says so; the
framework's task is filed in that tree when the task here is picked.

### Routed to a feature decision, not filed as tasks

| Finding | Claim | Where it goes |
|---|---|---|
| CR-45 | Nothing asks for tests in a generated project: Wyvern has a Testing area, but no rule that a feature gets a test task or that verification steps exist | `/feature new`: it changes what KoboldLair builds for a person |
| CR-46 | With the lifecycle layer off (every imported project) nothing stands behind a Kobold's Done; the acceptance check should run for every project | `/feature decide` on FEATURE-078 D5, which says a layer-off project behaves as before |

## Success criteria

- Every task below is done, each with a regression test where its acceptance asks for one
- A task of a project cannot reach Done on a failed step, a failed critical verification or a run that did not finish
- Every automatic loop on a task (retry, reopen, fix, revise, split, rerun) ends at a person or a terminal state

## Stories

- [[STORY-058]] Security & tenancy — TASK-281
- [[STORY-059]] Correctness & invariants — TASK-282 – TASK-303, TASK-314, TASK-316 – TASK-327, TASK-332, TASK-336
- [[STORY-060]] Contract drift — TASK-304, TASK-313
- [[STORY-061]] Reuse & dead code — TASK-305 – TASK-312, TASK-328 – TASK-331, TASK-333 – TASK-335, TASK-337 – TASK-341
