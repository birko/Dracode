---
id: TASK-255
parent: STORY-026
feature: FEATURE-029
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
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
pr: null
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

## Acceptance criteria

- [ ] Grill first:
  - what the card shows;
  - what a rejection does;
  - whether a timeout applies (TASK-023's timeout never covers approval cards);
  - how a refinement is proposed without being applied.
- [ ] `planRevisionApproval` and `taskRefinementApproval` knobs on TASK-023's `DecisionGate` (project overrides and the
      server default), off by default
- [ ] With a knob on, the proposal is stored and a card raised; the old plan or task stays in force until a person
      approves
- [ ] Acceptance-check approvals behave exactly as before (a regression test)

## Out of scope

- Whether the escalation goes to a person at all (TASK-023)

## Human test plan

- [ ] Turn on `planRevisionApproval`, make a task escalate WrongApproach, see the revision card, approve it, and see
      the new plan run

## Implementation plan

_Populated by `/tasks plan TASK-255` — leave empty until then._
