---
id: TASK-263
parent: STORY-028
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P1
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

# A failing project verification files fix tasks without end

## Context

Found 2026-12-07 in the live test of TASK-255/260 (throwaway server, Z.AI's glm-5.3).

- **What happened.** Project `retest-approach` finished its one task, and `WyvernVerificationService` ran its
  verification. The check was a `python -c "import subprocess; …"` step that failed every time on this machine,
  whatever the code did.
- **The loop.** Each failure filed a "Fix test failure" task (`VerificationFixTasks`). Its Kobold ran and finished
  Done, verification ran again and failed again, and a new fix was filed. "One fix per check type stays open" only
  waits for the previous fix to be Done.
- **The cost.** 23 fix tasks, each a full LLM run, in about 30 minutes, until the project was paused by hand.

## Acceptance criteria

- [ ] Grill first: the cap (fix rounds per check, per project); what happens at the cap (verification Failed, a
      person's card, a notification); and how a check that cannot pass in this environment is recognised (the
      command missing, the same output before and after a fix)
- [ ] Verification files at most the agreed number of fix rounds for a check, then stops and tells the person
- [ ] A fix that changes nothing the check reads (the same failure output) counts toward the cap and is reported as
      such
- [ ] Tests: a check that always fails produces no more than the cap's fix tasks

## Out of scope

- Why the `python` step failed here (Windows bash; `python` there is the store alias), apart from detecting it

## Human test plan

- [ ] On a throwaway server, a project whose verification step always fails stops after the cap and says so

## Implementation plan

_Populated by `/tasks plan TASK-263` — leave empty until then._
