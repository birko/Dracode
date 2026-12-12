---
id: TASK-260
parent: STORY-026
feature: FEATURE-029
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-07
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-255]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: 167
github-issue: null
jira-key: null
---

# "Ask for another proposal" keeps the task parked until the new card is raised

## Context

Found 2026-12-07 in TASK-255's live test (throwaway server, Z.AI's glm-5.3).

- **What happened.** A person answered a plan revision card with "Ask for another proposal: leave README.md out of this
  task". The answered card is resolved in the store first. The planner then took about a minute (rate-limited) to write
  the new proposal.
- **The race.** Meanwhile Drake's reload (`ReconcilePendingDecisionsAsync`) found the parked task with no open
  decision and unparked it. The task was picked up, ran and finished Done, and the new card arrived for a finished task.
- **A second gap.** `KoboldPlannerAgent.RevisePlanAsync` never returns null: when it cannot revise, it hands back the
  plan unchanged. So a failed re-proposal raised a card proposing the same plan.

## Acceptance criteria

- [x] While another proposal is being written, a reload leaves the task parked (Drake tracks the task, and the
      reconcile skips it)
- [x] With no new proposal (the planner gives the plan back unchanged, or the same as the card already showed), no
      card is raised, and the task resumes as it was
- [x] Tests for both, and mutation checks

## Out of scope

- The main WrongApproach route's own "Plan revision returned no changes" branch, which is never reached for the same
  reason: an unchanged plan is applied as a revision (a no-op) there

## Human test plan

- [x] On the throwaway server, answer a plan revision card with "Ask for another proposal: …" and see the task stay
      waiting until the new card comes. **Seen live 2026-12-12** (after TASK-269), below

## Implementation plan

1. `Drake._reproposing`: `AnswerProposalAsync` adds the task before `ProposeAgainAsync` and removes it after.
   `ReconcilePendingDecisionsAsync` leaves a parked task without an open decision alone while it is there
   (`IsReproposing`).
2. `ProposeAgainAsync` treats a revision with the same steps as the current plan, or as the card it answers, as no
   new proposal (`SameSteps`).
3. Tests: `ProposalApprovalTests` +2. One is the race as seen live: the planner, mid-call, runs Drake's reconcile.

## Notes

- 2026-12-07: full suite 1182/1182 (Release).
- 3 mutations, all killed: the reconcile guard removed, the task not marked, an unchanged plan proposed.
- An earlier full run showed one failure: the mutation script had left its last mutant built. Rebuilt, the suite passes.
- A restart while a proposal is being written leaves the task with no open decision. The next reconcile resumes it as
  it was, as a rejection would.
- **Live (2026-12-12, `proposal-260c`, with TASK-269):** the first card (08:30:08) was answered "Ask for another
  proposal: keep one module per helper, and add a shared _text.py…" at 08:30:27; the task stayed AwaitingHumanDecision
  with no run, reconcile or recovery until the new card came at 08:31:16 ("another plan_revision proposed"). Apply on it
  ran the task on the revised plan. The two earlier tries failed for TASK-269's reason: the run went on and the revision
  was dropped.
