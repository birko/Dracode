---
id: TASK-315
parent: EPIC-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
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

- [x] The cause is shown (the failing assertion and why)
- [x] The test no longer depends on timing or on state other tests share (e.g. the guard's exit code read from the
      guard, a wait on `ApplicationStopping`, or the class kept out of parallel runs with the other `ExitCode` users)
- [x] The full suite passes it repeatedly

## Out of scope

- The guard's behaviour itself (TASK-275, verified 2026-12-16).

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. Reproduce in a full run with the failure message (`--logger "console;verbosity=normal"`).
2. Suspected cause: `WebApplicationFactory`'s deferred host returns from `StartServer` when `ApplicationStarted` fires,
   through a callback registered after the guard's; token callbacks run last-registered first, so the test thread can
   go on before the guard's callback has set the exit code and called `StopApplication` on the app's thread.
3. Fix in the test: wait (bounded) for `ApplicationStopping` before asserting, then read the exit code.
4. Prove it: delay the guard's callback (mutation) — the old test fails, the new one passes; then a full suite run.

## Outcome

The test was flaky because `WebApplicationFactory.StartServer()` sometimes threw `ObjectDisposedException`. The guard
stops the server as soon as it has started, Program's `app.Run()` then returns and disposes the host on the app's
thread, and `StartServer` still reads the bound addresses from that host after starting it. Neither assertion nor the
shared `Environment.ExitCode` was involved. The test now takes the app's lifetime through an `IStartupFilter` as the app
starts, treats a host already disposed by the time `StartServer` returns as the server having stopped, and checks the
503 only while the host is still up. The guard itself is unchanged.

- **Evidence:** before, 2 of 150 runs of the test body failed; after, 300 of 300 passed, 4 of them through the
  host-already-gone branch. Full suite 1694/1694. A full run before the fix also passed 1694/1694, so one run proves
  nothing either way; the stress counts are the evidence.
- **Judgement call:** testing the guard on a hand-built `WebApplication` (no Program) would have removed the race, but
  it would no longer check that Program wires the guard in, which is what this test is for. Kept on Program.
- **Not covered every run:** the 503 answer is checked only on runs where the host is still up (most of them); when
  the app's thread wins, only the stop and the exit code are checked.
- Flagged, not fixed: nothing.

## Progress log

- step 2 — picked at the user's request ("ok do 315"); it failed in 3 of the last 4 full runs, so every close works around it
- step 3b — planned: one file, cause to be shown first
- step 3 — rescoped: neither assertion fails. Reproduced 2 in 150 runs of the test body: `StartServer` itself throws
  `ObjectDisposedException` (`WebApplicationFactory.GetServerAddressFeature`). The guard stops the app at
  `ApplicationStarted`, Program's `app.Run()` returns and disposes the host on the app's thread, and `StartServer` reads
  the bound addresses from that host after its start; the app's thread is sometimes first. A full run before the fix
  passed (1694/1694); delaying the guard's callback 300 ms did not make it fail (`StartServer` waits for the callback),
  which ruled out the ordering of the assertions and the shared exit code
- step 4 — layer: local (the test's use of `WebApplicationFactory` on a server that stops itself)
- step 5 — fix in DraCode.KoboldLair.Tests/Auth/PublicAccessTests.cs: the lifetime is taken from the app as it starts
  (`IStartupFilter`), a host already disposed by `StartServer`'s time is the server having stopped, the 503 is checked
  only while the host is up; `Stop` also takes an `ObjectDisposedException`. Stress: 150 runs + the class, 187/187
- step 6 — old test, 150 runs of its body: 2 failed (`ObjectDisposedException` from `StartServer`); new test, 300 runs:
  300/300, 4 of them through the host-already-gone branch (each a run the old test failed). No single test can
  fail on demand here: the race is between `WebApplicationFactory` and the app's thread, so the stress counts are the
  evidence; the other assertions (stopping cancelled, exit code 1, 503 while up) are contract pins
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — full suite 1694/1694; handed to close; outcome in status:, commit in git log
