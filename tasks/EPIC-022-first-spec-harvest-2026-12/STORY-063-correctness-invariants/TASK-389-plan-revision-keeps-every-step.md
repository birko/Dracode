---
id: TASK-389
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-39, SH-111, SH-38, SH-45]
pr: null
github-issue: null
jira-key: null
---

# A revised plan loses, repeats or misjudges steps

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-39 (P2).** A plan revision drops steps that were auto-skipped because of the failed step, and the planner is not told they existed.
  - Where: `DraCode.KoboldLair/Agents/KoboldPlannerAgent.cs:738-749 and 793-803`
  - When: A step fails for good, its dependent steps are auto-skipped, and the Kobold's reflect then escalates WrongApproach in the same run.
  - Fix: List the skipped steps with the blocked prefix among the steps that need revision.
- **SH-111 (P2).** Stall detection counts reflections made before the plan was revised.
  - Where: `DraCode.KoboldLair/Agents/Tools/ReflectionTool.cs:184`
  - When: A Kobold stalls on a step, the plan is revised, and its first reflection on the replacement step reports lower progress: it escalates at once, stopping the run, asking for another revision and using another of the 8 automatic attempts. The second reflection can do the same.
  - Fix: Count only reflections made since the last plan revision (stamp the revision time, or mark the earlier entries).
- **SH-38 (P3).** A plan revision can produce two steps with the same Index, because kept completed steps keep their old numbers while new steps are numbered from completedCount+1.
  - Where: `DraCode.KoboldLair/Agents/KoboldPlannerAgent.cs:793-803`
  - When: Step 1 completed, step 2 failed, independent step 3 completed, then a WrongApproach escalation revises the plan.
  - Needs: Only the ambiguous numbering by default; a wrong step is changed with Planning:CoherenceCheck or AllowPlanModifications on
  - Fix: Renumber every merged step 1..n, the kept ones included.
- **SH-45 (P3).** A step rewritten by the coherence check keeps its old ExpectedContent.
  - Where: `DraCode.KoboldLair/Services/PlanCoherence.cs:151-164`
  - When: The coherence check rewrites a later step whose expected_content names something the rewrite no longer produces.
  - Needs: KoboldLair:Planning:CoherenceCheck=true
  - Fix: Clear ExpectedContent on a rewritten step, or have the check return a new one.

## Acceptance criteria

- [ ] SH-39 no longer happens
- [ ] SH-111 no longer happens
- [ ] SH-38 no longer happens
- [ ] SH-45 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-389` — leave empty until then._
