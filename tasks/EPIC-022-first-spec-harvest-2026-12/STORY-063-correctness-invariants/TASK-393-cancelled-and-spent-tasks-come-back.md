---
id: TASK-393
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-93, SH-94, SH-109, SH-110, SH-113, SH-176]
pr: null
github-issue: null
jira-key: null
---

# Cancelled and given-up tasks come back

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-93 (P2).** Overturning an agent's answer brings a cancelled task back to the queue.
  - Where: `DraCode.KoboldLair/Orchestrators/DecisionParking.cs:433`
  - When: An agent answers a task's question, the person cancels the task, then overturns the answer on the card that is still shown.
  - Fix: Leave a Cancelled task as it is on both reopen paths, recording only the overturn.
- **SH-94 (P3).** A task cancelled while its ask_human question is climbing the chain can be parked again, which overwrites the cancel.
  - Where: `DraCode.KoboldLair/Orchestrators/DecisionParking.cs:383`
  - When: A person cancels a task during the seconds its ask_human question is climbing the levels and no level answers.
  - Fix: Pass the token through AskHumanAsync and the chain, and refuse to park a Cancelled (or Done) task inside the park lock.
- **SH-109 (P3).** The attempt budget does not stop a parked escalation that is answered 'Handle it automatically' or times out.
  - Where: `DraCode.KoboldLair/Orchestrators/EscalationRouter.cs:SettleEscalationAsync; EscalationRouter.Attempts.cs:38; DecisionParking.cs:257`
  - When: A task at 8 automatic attempts whose escalation the gate sent to a person; the card times out or is answered 'Handle it automatically'. With a timeout set it can repeat.
  - Needs: Decision gate sending escalations to a person (personDecidesFromPriority or personDecidesBelowConfidence); decisionTimeoutMinutes for the unattended repeat
  - Fix: In GiveUpAttemptsAsync, tell a task parked on an open decision from one whose decision is being settled; unpark the latter and raise the budget card (or fail it).
- **SH-110 (P3).** A plan revision applied from a proposal card that timed out is not counted as an automatic attempt.
  - Where: `DraCode.KoboldLair/Orchestrators/EscalationRouter.Proposals.cs:ApplyProposalAsync`
  - When: Every WrongApproach revision is proposed on a card nobody answers, the card times out, and the revision is applied again and again without reaching MaxAutomaticAttempts.
  - Needs: planRevisionApproval on and decisionTimeoutMinutes set
  - Fix: Call CountAttempt in the plan-revision branch when the proposal is applied by a timeout.
- **SH-113 (P3).** A task that no agent type could take is failed as a transient error, so recovery can retry it.
  - Where: `DraCode.KoboldLair/Orchestrators/EscalationRouter.Reassignment.cs:FailUnassignableAsync`
  - When: A task escalates WrongAgentType when coding was already tried and Wyvern names no untried type, or a person answers its card 'Handle it automatically' with no type left.
  - Fix: Pass category: Permanent in FailUnassignableAsync, and make GaveUpReason skip it as its own fix task is filed.
- **SH-176 (P3).** A task a person chose to fail for good at the automatic attempt limit comes back as a new decision card when an earlier fix task finishes.
  - Where: `DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs:346`
  - When: A task with an open fix task (e.g. monitor-*) uses its attempts, the person answers 'Handle it automatically', then the fix task finishes.
  - Needs: lifecycle layer on for the project (non-acceptance fix tasks)
  - Fix: Skip failed tasks whose error starts with ErrorClassifier.AttemptsSpentPrefix in ReopenFixedTasks.

## Acceptance criteria

- [x] SH-93 no longer happens
- [x] SH-94 no longer happens
- [x] SH-109 no longer happens
- [x] SH-110 no longer happens
- [x] SH-113 no longer happens
- [x] SH-176 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-93.** An overturn on a cancelled task records the person's answer and changes nothing else, with or without a Drake
   holding it; the reply says the task stays cancelled (`AgentAnswerReviewOutcome.TaskCancelled`).
2. **SH-94.** The run's cancellation reaches the question chain, a Done or Cancelled task is never parked, and a cancel does
   not interleave with a park (`DecisionParking.WhileNotParkingAsync`). A card refused for that reason fails nothing.
3. **SH-109.** `GiveUpAttemptsAsync` moves a task parked on a settled decision to the budget card
   (`ParkTaskAsync(replaceSettled)`), without returning it to the queue between.
4. **SH-110.** A revision applied by its card's timeout counts as an automatic attempt; an approved one does not.
5. **SH-113.** A task no agent type could take fails as permanent, and recovery files no second fix task for it.
6. **SH-176.** A finished fix does not reopen a task that was given up on.

Tests: `AgentAnswerReviewTests`, `AskHumanChainTests`, `DecisionParkingTests`, `AcceptanceGateTests`, `AttemptBudgetTests`,
`ProposalApprovalTests`, `TaskReassignmentTests`.
