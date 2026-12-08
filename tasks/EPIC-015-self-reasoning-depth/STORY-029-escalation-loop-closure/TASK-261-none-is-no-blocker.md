---
id: TASK-261
parent: STORY-029
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-07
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

# A blocker written as "None" is no blocker

## Context

Found 2026-12-07 in the live test of TASK-026/255/257/258 (Z.AI's glm-5.3).

- **What the model writes.** It fills `reflect`'s optional `blockers` with the text "None" (or "None — …") when nothing
  blocks it.
- **What the monitor does.** `ReasoningMonitorService` counts three equal blockers in a row as a stuck task and raised
  a WrongApproach escalation: "Same blocker reported 3 consecutive times: None."
- **What followed.** On a healthy task, the planner revised the plan, and with approval on, a person got a card whose
  reason read "Why: None.".

## Acceptance criteria

- [x] `reflect` stores no blocker for an empty value or one that only says there is none ("None", "n/a", "no blockers",
      "None — …"); the monitor and the notes read it as none
- [x] The repeated-blocker check never fires on such values (a test with three "None" reflections)
- [x] TASK-026's notes and TASK-255's cards fall back to the escalation's summary, as they do for a missing blocker

## Out of scope

- The other monitor checks

## Human test plan

- [x] None: automated tests cover it

## Implementation plan

1. `Services/ReflectionBlockers`:
   - `Meaningful` reads null, blank, "None", "n/a", "nothing", "no blocker(s)" (with "so far" or "yet"), and "-" as no
     blocker, each alone or followed by punctuation or a dash; "None of the tests pass" stays a real blocker;
   - `Latest` gives the last real blocker;
   - `Repeated` gives the blocker the last N reflections all report (case ignored), null when any of them has none.
2. The `reflect` tool stores `Meaningful(blockers)`.
3. `ReasoningMonitorService.CheckRepeatedErrors` uses `Repeated`.
4. The notes (`EscalationResolutionNote` ×3), the proposal reason (`Drake.Proposals`), the reassignment blocker, and the
   planner's and Wyvern's prompts use `Latest` / `Meaningful`, so an older stored "None" reads as none too.

## Notes

- 2026-12-08: `ReflectionBlockersTests` (23); full suite 1217/1217 (Release).
- 8 mutations, all killed. A first ninth (dropping an explicit null check in `Repeated`) was an equivalent mutant: the
  check was redundant and was removed.
- The monitor's one-line wiring to `Repeated` has no test of its own: `ReasoningMonitorService` has no test harness.
  The helper it calls is tested.
