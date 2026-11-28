---
id: TASK-214
parent: STORY-052
feature: FEATURE-078
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-11-25
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-211]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Dragon's interview records a decision ledger per feature

## Context

FEATURE-078 D6. Dragon's requirement interview records a decision ledger per feature (approved / deferred /
changed / removed, with reasons); only approved or changed decisions are broken into tasks. It is also where agent
answers (D21) and the person's definitions are recorded.

Decisions: FEATURE-078 D6.

## Acceptance criteria

- [x] Each feature Dragon captures has a decision ledger with states and reasons
- [x] Only approved or changed decisions become tasks
- [x] The ledger is shown in Dragon and the web UI

## Out of scope

- The other FEATURE-078 decisions, each in its own task

## Human test plan

- [x] Capture a feature with Dragon, approve one decision and defer another: only the approved one becomes tasks

## Implementation plan

Decided by the person (2026-11-28): the ledger lives on the feature; it follows the lifecycle switch (TASK-211); a
decision covers the whole feature's choices; choices are proposed with Dragon's recommendation, then decided.

1. `FeatureLedger` (`Models/Tasks/FeatureLedger.cs`): `Feature.Decisions` (D1, D2, …; proposed, approved, deferred,
   changed, removed; the person's reason, Dragon's recommendation, an append-only history keeping a changed decision's
   former text). `Add`, `Decide` (refuses no reason, an unknown state or id), `Buildable` (approved and changed, or null
   with no ledger). Saved in the features sidecar.
2. Wyvern: `FeaturesSection` lists, per feature with a ledger, the decisions to build and those not to; a feature with
   nothing decided to build is named only as not to be built yet and stays Ready. `Wyvern.LifecycleEnabled` asks the
   project live (`WyvernFactory.ProjectLifecycle`, set by `ProjectService`). A feature with a proposed decision holds
   the analysis and the re-analysis of a changed specification (`ProjectService.FeaturesAwaitDecisionsAsync`, through
   `AnalysisWaitsOnPersonAsync` and `WyvernProcessingService`).
3. `manage_feature` `add_decision` (decision + recommendation required) and `decide` (state + reason, `new_text` for
   changed), refused on a project without the layer; `list` shows each ledger. Each change refreshes the lifecycle layer.
   Sage and Dragon prompts: propose with a recommendation, record only the person's verdict.
4. The lifecycle layer renders `docs/features/FEATURE-NNN-*/decisions.md` (table and history) for a feature with a
   ledger.
5. REST `GET /projects/{id}/features` carries `decisions`; the Spec tab shows each decision with its state and the
   reason or recommendation.

## Notes

- Tests: `FeatureLedgerTests` (model, Wyvern's section), `FeatureLedgerToolTests` (tool, sidecar, layer off),
  `ProjectLayerTests` (decisions.md), `WyvernQuestionsTests` (the hold and the analysis prompt), e2e `workspace.spec.ts`
  (Spec tab). Full suite 840 passed; e2e 199 passed.
- Human test (throwaway server, Testing, live vLLM model): Dragon created `diner-orders` with the layer on and recorded
  card, loyalty points and PDF receipt as proposed with its recommendations, without deciding them. The spec approved
  while they were open sat at WyrmAssigned for over two Wyvern cycles with no analysis. The person then changed D1 (card
  or contactless phone), deferred D2 and removed D3, each with a reason; `decisions.md` and REST showed the states and
  history. Wyvern then planned ten tasks with card and contactless phone payment, and loyalty points and PDF only as
  exclusions.
- Seen, not this task's: Dragon noted the specification's version history listed one entry after two updates
  (TASK-226); two tasks of one feature raced to create its worktree ("already exists"), and the second waited.
- Agent answers (D21) and the person's definitions are not copied into the ledger: they stay in the decision store
  (TASK-208) and the specification's Definitions (TASK-207).
- A decision approved on a feature already planned is recorded with a note to put it in a new feature; it is not
  re-planned on the old one.
