---
id: TASK-079
parent: STORY-044
feature: null
# status: todo | in-progress | review (code done, sign-off pending) | blocked | done | cancelled
status: done
priority: P2
assignee: ai
created: 2026-09-23
depends-on: [TASK-078]
blocks: []
related: [TASK-078]
findings: []
pr: null
github-issue: null
jira-key: null
---

# Thread the cancellation token through the tool bodies

## Context

[[TASK-078]] migrated all 41 `Tool.ExecuteAsync` overrides to the signature that takes a
`CancellationToken`, which got this repo compiling again. It **added the parameter and used it in
almost nothing**: 24 of the 41 files contain `await`, and exactly 1 passes the token onward.

So the agent run loop passes a token believing tool execution can be cancelled, and for practically
every tool it cannot. These tools run git commands, touch the database, read and write files and
call out to services — a long one cannot currently be interrupted.

⚠ This is the same failure the framework declined to build into the base class. Birko `TASK-483`
rejected a virtual overload precisely because it would let a tool *"accept a `CancellationToken` and
silently discard it"*. TASK-078 has left 40 tools doing exactly that — the difference being that the
omission is visible per file and fixable, rather than hidden in an abstract. That difference is only
worth something if someone actually fixes it.

## Acceptance criteria

- [x] Every awaited call inside a tool body that accepts a `CancellationToken` is passed the one the
      method received
- [x] Long-running loops inside tool bodies check `cancellationToken.ThrowIfCancellationRequested()`
      at a sensible interval
- [x] A tool that genuinely has nothing cancellable says so in a one-line comment, so "unused" is a
      recorded decision rather than an oversight — the distinction TASK-078 could not make in bulk
- [x] **Proven, not assumed:** at least one long-running tool is shown to actually stop when its
      token is cancelled. A signature that accepts a token proves nothing
- [x] `DraCode.slnx` builds and `DraCode.KoboldLair.Tests` stays green

## Out of scope

- Changing any tool's behaviour beyond cancellation.
- The framework's `Tool` contract — settled in Birko `TASK-483`.

## Human test plan

- [x] Start a long-running tool through the agent loop, cancel it, and confirm it stops rather than
      running to completion. Expected before this task: it runs to completion.

## Implementation plan

- **Sweep (delegated, then reviewed):** each of the 43 tools under `Agents/Tools` either passes its token to every
  awaited call that accepts one, checks it in loops that do real work, and rethrows `OperationCanceledException` before
  a broad `catch`; or says in one comment line that nothing in it takes a token.
- **Review undid two spots:**
  - `specification.md` writes take no token: a half-written specification is worse than a late stop.
  - `UpdatePlanStepTool`'s bookkeeping loops don't check it: they run after the step is recorded, and a throw there
    would report a failure for a change already made.
- **The long-running tool, made cancellable end to end:** `delegate_to_council`'s delegate takes the token
  (`Func<string, string, CancellationToken, Task<string>>`). The chain runs through `DragonAgent` and
  `DragonService.DelegateToCouncilAsync` (which rethrows a cancellation instead of answering "Error from …") to each
  council member's `ProcessTaskAsync`, then to `ContinueAsync`.

## Notes

- **Done 2026-12-03.** 42 tool files changed, plus `DragonAgent`, `DragonService` and the four council members.
- **Calls that still take no token:** a number of awaited callees take none: SpecificationService's static helpers,
  KoboldPlanService saves, DrakeFactory's task operations, DecisionDesk, PreviewService, and the tools' constructor
  callbacks. Those tools say so in their comment. Giving the services tokens is beyond this task.
- **Where a cancellation comes from:**
  - Kobold runs are cancelled by parking and shutdown, and their tools now honour it.
  - A Dragon reply is started without a token, by design (TASK-187: a running reply cannot be stopped). So the council
    chain carries cancellation wherever a caller supplies a token, and today Dragon does not.
- **Proof:** `ToolCancellationTests` runs a real agent loop.
  - Dragon's model calls `delegate_to_council`; a real Sentinel's model call waits on its token.
  - Cancelling Dragon's run ends it in milliseconds with `OperationCanceledException`, and the member's model saw the
    cancellation.
  - Mutations: Sentinel not passing the token, or the tool dropping it, leaves the run hanging until the test's 10 s
    guard. Both fail.
- **Tests:** full suite 1009/1009, and the solution builds.
- **Human test:** run as the automated end-to-end test above, through the agent loop. Before the change, the same test
  hangs, which is the "runs to completion" the plan expected.
