---
id: TASK-404
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-130, SH-131, SH-132, SH-133, SH-134, SH-177]
pr: null
github-issue: null
jira-key: null
---

# Acceptance check: limits, notes and wording

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-130 (P3).** The configured MaxAcceptanceReopens is ignored for failed verification steps when the acceptance check is off.
  - Where: `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:202,434`
  - When: A project without the lifecycle layer and MaxAcceptanceReopens = 5: a task whose build step fails is failed after 2 reopens.
  - Needs: MaxAcceptanceReopens changed from 2, with the acceptance check and the lifecycle layer off
  - Fix: Read _drake._verification?.MaxAcceptanceReopens, as MaxAutomaticAttempts already does.
- **SH-131 (P3).** A fix task of kind 'acceptance', 'failure' or 'monitor-*' can file another fix task for its own comment findings.
  - Where: `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:176`
  - When: A failure fix task passes its checks with one comment finding: an extra Low-priority task is filed and run.
  - Needs: Lifecycle layer on
  - Fix: Return early when task.FixesTaskId is not null.
- **SH-132 (P3).** A task approved by a person never gets a handoff note.
  - Where: `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:448`
  - When: A task parked on a review or escalation card is approved; the tasks depending on it hear of its files but get no interface/choices note.
  - Needs: The lifecycle layer or TaskAcceptanceEnabled (otherwise only a repeatedly failed Critical step can park, and that also needs the layer)
  - Fix: Write the note before the commit in ParkForReviewAsync and EscalateAcceptanceAsync (the diff is gone at approval).
- **SH-133 (P3).** The exports check's fallback to a task's committed files never finds them in a new project.
  - Where: `DraCode.KoboldLair/Services/TaskAcceptanceService.cs:147`
  - When: A task whose title and first sentence name no file but which has an Exports clause was committed on a review card, sent back, and is checked again.
  - Needs: The lifecycle layer or TaskAcceptanceEnabled
  - Fix: Rebase OutputFiles onto the code folder (strip its path inside the repository) before looking them up.
- **SH-134 (P3).** A review answer starting with 'Rejected' loses only 'Reject', leaving a garbled note.
  - Where: `DraCode.KoboldLair/Models/Tasks/AcceptanceReview.cs:27`
  - When: A person types 'Rejected: the list crashes' on a review card.
  - Needs: The lifecycle layer or TaskAcceptanceEnabled
  - Fix: Match approve(d)/reject(ed) as whole words before stripping.
- **SH-177 (P3).** The status-change reason published for a reopened task contains the code fragment "_drake." before "Acceptance check failed".
  - Where: `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:243`
  - When: Any reopen by the acceptance check.
  - Needs: acceptance check on (setting or lifecycle layer)
  - Fix: Remove '_drake.' from the three strings.

## Acceptance criteria

- [ ] SH-130 no longer happens
- [ ] SH-131 no longer happens
- [ ] SH-132 no longer happens
- [ ] SH-133 no longer happens
- [ ] SH-134 no longer happens
- [ ] SH-177 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-404` — leave empty until then._
