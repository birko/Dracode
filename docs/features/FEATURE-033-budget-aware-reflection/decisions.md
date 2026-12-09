---
id: FEATURE-033
created: 2026-05-31
---

# Budget- and cost-aware reflection — Decisions

> Decision ledger for stakeholders. One state per row. Rows are never deleted.

## Decisions

| ID | Decision | State | Rationale | Date | By | → Tasks |
|----|----------|-------|-----------|------|----|---------|
| D1 | Expose real per-task spent tokens / estimated cost and remaining budget to the worker's reflection context | changed | Spent cost against the budget that applies, not tokens: budgets are in dollars. A task budget (new, `TaskBudgetUsd`, set in Settings → Budgets) when set, else what the project budget had left for the task | 2026-12-08 | user | TASK-027 |
| D2 | Let reflection factor budget into its decision (e.g. escalate to split earlier with "80% budget at 40% progress" evidence) | approved | Budget 80%+ used while plan progress is under half that share escalates NeedsSplit with the evidence; reflect's reply always shows the spend | 2026-12-08 | user | TASK-027 |
| D3 | Replace/augment the monitor's budget-exhaustion check with real spend vs. the configured budget | approved | With the flag on the monitor uses the same rule in place of the reflection-count heuristic; a repeat files the budget fix kind as before | 2026-12-08 | user | TASK-027 |
| D4 | Keep this as reasoning input only — existing budget enforcement stays the authority on blocking calls | approved | The task budget is never enforced; the existing daily, monthly and project budgets stay the only blocking path | 2026-12-08 | user | TASK-027 |
| D5 | Fall back gracefully to today's iteration-based behaviour when cost tracking is disabled | approved | With cost tracking off nothing reads spend, and reflect and the monitor behave exactly as before | 2026-12-08 | user | TASK-027 |
| D6 | Ship behind a feature flag, default off until measured | approved | `KoboldLair:Reflection:SpendAware`, off by default | 2026-12-08 | user | TASK-027 |

**States:** proposed · approved · deferred · changed · removed.
Only `approved` and `changed` generate tasks.

## History log
- 2026-05-31 — feature created from STORY-030; decisions seeded from the story behaviour and TASK-027 acceptance criteria, all proposed pending /feature decide.
- 2026-12-08 — decided while grilling TASK-027: D1 changed (cost, not tokens; a new task budget, else the project's remainder), D2–D6 approved. Built in TASK-027.
