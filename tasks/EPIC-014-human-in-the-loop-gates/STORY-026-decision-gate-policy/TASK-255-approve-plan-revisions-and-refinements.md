---
id: TASK-255
parent: STORY-026
feature: FEATURE-029
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-06
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-023, TASK-257]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: 166
github-issue: null
jira-key: null
---

# A person approves a plan revision or task refinement before it is applied

## Context

Split from TASK-023 while grilling it (2026-12-06; FEATURE-029 D2 changed). TASK-023's decision-gate policy decides
whether an escalation goes to a person at all. This task covers the policy's other two knobs: once an escalation is
handled automatically, its result waits for a person before it is applied.

- **Plan revision.** On a WrongApproach escalation, `KoboldPlannerAgent.RevisePlanAsync` produces a revised plan, and
  `Drake` applies it at once (`ApplyRevision`, then the Kobold's plan is swapped and saved).
- **Task refinement.** On TaskInfeasible / NeedsSplit / MissingDependency, `Wyvern.RefineTaskAsync` applies its own
  refinement inside the call, and Drake then fails the original task.

**What makes this its own task.** Today's `Approval` decision source always means the acceptance check:
`ResolvePendingDecisionAsync` hands every Approval answer to `ApplyReviewAsync`, whose only discriminator is
`Escalation != null`. A revision or refinement card needs its own kind (a new `PendingDecisionSource` member, or a
discriminator), its own answer semantics (approve applies the proposal; reject keeps the old plan and does what?), and
its own rendering of the proposal. Refinement also has to be split into "propose" and "apply", since Wyvern applies
inside its call.

**Correction (2026-12-06, TASK-026's grill).** `Wyvern.RefineTaskAsync` applies nothing: it returns an action fixed by
the escalation type and a summary of the model's reply (TASK-257). The refinement half of this task waits for TASK-257,
which makes a refinement change the tasks at all. Since TASK-257 (2026-12-07), Wyvern only proposes
(`WyvernRefinementResult`) and Drake applies it (`Drake.RefineEscalatedTaskAsync`), so a card can hold the proposal and
apply it on approval.

**Grilled 2026-12-07.**

- **The card.** It shows the change: the kept and new steps, or the split parts, dependency, rewrite or removal. It also
  gives the planner's or Wyvern's reason. Its options are **Apply** (recommended: the automatic route chose it),
  **Reject**, **Ask for another proposal**, and free text.
- **Reject.** Nothing is applied. The task resumes on its old plan or text, and the Kobold hears the rejection and the
  person's words.
- **Ask for another proposal** (the user's addition). The planner or Wyvern is asked again with the person's words, and
  the task stays parked on a new card. Free text naming no option asks for another proposal with those words.
- **Timeout.** The gate's `DecisionTimeoutMinutes` applies the change; with none set, the card waits.
- **Which changes wait.** Only changes answering an escalation, not those made for an explicit disposition: the
  acceptance check's reopen, an overturn, a person's "Handle it automatically", a timeout.

## Acceptance criteria

- [x] Grill first (above)
- [x] `planRevisionApproval` and `taskRefinementApproval` knobs on TASK-023's `DecisionGate`, as project overrides and
      the server default, off by default. They are changed through REST, Warden's `decision_gate`
      (`plan_revision_approval`, `task_refinement_approval`) and the Settings tab
- [x] With a knob on, the proposal is stored (`PendingDecisionSource.Proposal`, `ProposalJson`) and a card raised. The
      task is parked (its run stops), and the old plan or task stays in force until a person approves
- [x] Acceptance-check approvals behave exactly as before: the existing acceptance and review suites pass unchanged, and
      the acceptance reopen's revision never waits (a test)

## Out of scope

- Whether the escalation goes to a person at all (TASK-023)

## Human test plan

- [x] Turn on `planRevisionApproval`, make a task escalate WrongApproach, see the revision card, approve it, and see
      the new plan run. Done live (2026-12-07): see "Live test" below.

## Implementation plan

1. **The proposal and the policy:**
   - `ChangeProposal` (Models/Tasks): kind, description, reason, and the revised plan or Wyvern's refinement. It is
     stored as JSON on the decision (`PendingDecision.ProposalJson`, column added at startup), and `Read(answer)` gives
     the verb and the words after it;
   - `PendingDecisionSource.Proposal = 3` is appended;
   - `IProposalApprovalPolicy` / `ProposalApproval` is implemented by `DecisionGate.ApprovalFor` and set through
     `DrakeFactory.ProposalPolicy` → `Drake.ProposalPolicy`.
2. **Drake:**
   - before `ApplyRevision` on the WrongApproach route, and before `ApplyRefinementAsync` (split out of TASK-257's
     `RefineEscalatedTaskAsync`), `ProposeAsync` parks the task on the card when there is no disposition and the knob
     is on;
   - `AnswerProposalAsync` handles Apply, Reject and Ask again (`ProposeAgainAsync` makes a new decision while the task
     stays parked);
   - `ExpirePendingDecisionsAsync` applies a timed-out proposal instead of re-running the route.
3. **The card and the Kobold:**
   - `PendingDecisionNotification`: the choice schema and the Apply recommendation;
   - `HumanAnswer`: what the Kobold hears for each answer and for a timeout. A proposal answer carries words to
     dependent tasks only when the person wrote some.
4. **Where the knobs are changed:** REST knobs and validation, Warden's tool, and the panel's two selects.

## Notes

- 2026-12-07:
  - .NET suite 1180/1180 (Release);
  - Playwright 214/214 on a throwaway client host (Testing, no launch profile), `decision-gate.spec.ts` +1.
- 20 mutations, all killed (among them: Reject applying, Ask again unparking, a timeout re-running the route, free text read as Apply, the proposal not stored).
- A proposal answered while no Drake holds the task (`DrakeFactory`'s store fallback) is recorded. The next Drake then
  finds the parked task with no open decision and resumes it unchanged, as a rejection would.
- Status `done` after the live test.
## Live test (2026-12-07)

Run on a throwaway server (Testing environment, scratch database) with `pi-zai` (Z.AI's glm-5.3), its row copied
read-only from the real database with the user's approval. The projects had steered specifications, telling the agent
which escalation to raise at its first reflection.

- **The card.** It showed in the dock with Apply / Reject / Ask for another proposal, free text, and "Recommended:
  Apply — the automatic route chose this change". Apply on `steer-approach`'s card revised the plan, and the task ran
  the new steps.
- **A natural card too.** The reasoning monitor escalated `ledger-report`'s test task (a "None" blocker counted three
  times; TASK-261), and the revision waited on a card.
- **Found: TASK-260.** "Ask for another proposal" raced Drake's reload. The answered card was resolved before the
  planner wrote the new proposal, the reload unparked the task, and it ran and finished before the new card arrived.
