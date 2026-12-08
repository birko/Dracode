---
id: TASK-263
parent: STORY-028
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

**Grilled 2026-12-08.**

- **Cap.** 3 fix rounds per check, counted from that check's fix tasks in the project.
  `KoboldLair:Verification:MaxFixRounds` changes it.
- **At the cap.** No more fix tasks. The project goes to Failed, its verification Failed, and its report gets a "Gave
  up" section naming the check, why and its command. A `verification_failed` notification shows in the bell and in
  Needs you ("Verification gave up").
- **Early stops.** A check failing with the same output right after its fix stops at once. A check whose command cannot
  run here (exit 127 or 9009, "command not found", "is not recognized as …") gets no fix at all.
- **Others.** When any check gives up, no fix is filed for the others either: the project cannot pass, so a fix round
  would be wasted.

## Acceptance criteria

- [x] Grill first (above)
- [x] Verification files at most `MaxFixRounds` fix rounds for a check, then stops and tells the person
- [x] A fix that changes nothing the check reads (the same failure output) stops it at once, reported as such
- [x] Tests: a check that always fails produces no more than the cap's fix tasks (`VerificationGiveUpTests`, through
      the real service and a real shell step)

## Out of scope

- Why the `python` step failed here (Windows bash; `python` there is the store alias), apart from detecting it

## Human test plan

- [x] On a throwaway server, a project whose verification step always fails stops after the cap and says so. Covered
      by `VerificationGiveUpTests`, which runs the real service and a real bash step on a Testing host with no model.
      The bell and Needs you are covered by the server test plus `needs-you.spec.ts`.

## Implementation plan

1. `VerificationFixTasks.AddAsync(path, checks, VerificationFixLimits?, logger)` returns a `VerificationFixOutcome`:
   the tasks added, or the checks that gave up. A check gives up (`GiveUpReason`) when:
   - its command cannot run here (`CannotRunHere`);
   - its fix rounds reached the cap;
   - it fails again with the same normalised output its last fix recorded.

   If any check gives up, nothing is filed. With no limits, the behaviour is as before.
2. `WyvernVerificationService` reads `MaxFixRounds` (default 3). It calls `GiveUp` on any give-up: the report's "Gave
   up" section, the project's error message, status Failed, and a `verification_failed` notification
   (`ProjectNotificationService.VerificationFailedType`, passed in from `Program.cs`).
   `RunVerificationAsync` is now internal, for the test.
3. Needs you lists pending `verification_failed` notifications (`NeedsYouEndpoints.VerificationFailed`); the client
   labels them "Verification gave up" (danger).

## Notes

- 2026-12-08:
  - .NET suite: one unrelated flaky failure, `TaskAcceptanceGateTests` reading a debounced plan before it was written;
    fixed there by flushing first;
  - Playwright 215/215.
- 12 mutations, all killed. One survived at first: the exit-127 case also said "command not found"; a case with exit 127 alone was added.
- 2026-12-08: full suite 1194/1194 (Release).
