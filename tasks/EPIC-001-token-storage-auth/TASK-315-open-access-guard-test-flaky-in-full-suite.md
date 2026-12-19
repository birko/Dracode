---
id: TASK-315
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: in-progress
priority: P3
picked-by: fix-next
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-16
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [FIELD-059]
pr: null
github-issue: null
jira-key: null
---

# The open-access guard test fails now and then in the full suite

## Context

Found during TASK-292's full run (2026-12-16): `PublicAccessTests.With_sign_in_off_on_every_interface_the_server_refuses_requests_and_stops`
(TASK-275) failed once in the full suite (1534/1535) and passed 3 of 3 runs alone. The suite before (1527/1527) passed
it. The test asserts `Environment.ExitCode == 1` and that the host's `ApplicationStopping` is already cancelled right
after the factory starts. `Environment.ExitCode` is process-wide and other test classes run in parallel (three uses
in the suite), and the guard stops the host at `ApplicationStarted`, so either assertion can race. The failure message
was not captured: reproduce it first (run the full suite until it fails, or the class in parallel with the other
`Environment.ExitCode` users).

## Acceptance criteria

- [ ] The cause is shown (the failing assertion and why)
- [ ] The test no longer depends on timing or on state other tests share (e.g. the guard's exit code read from the
      guard, a wait on `ApplicationStopping`, or the class kept out of parallel runs with the other `ExitCode` users)
- [ ] The full suite passes it repeatedly

## Out of scope

- The guard's behaviour itself (TASK-275, verified 2026-12-16).

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-315` — leave empty until then._

## Progress log

- step 2 — picked at the user's request ("ok do 315"); it failed in 3 of the last 4 full runs, so every close works around it
