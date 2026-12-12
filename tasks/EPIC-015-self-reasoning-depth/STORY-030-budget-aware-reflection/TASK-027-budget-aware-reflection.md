---
id: TASK-027
parent: STORY-030
feature: FEATURE-033
status: done
priority: P2
assignee: ai
created: 2026-05-29
depends-on: []
blocks: []
pr: 175
github-issue: null
jira-key: null
---

# Surface real token/cost spend into reflect tool & monitor

## Context

`ReflectionTool` reports progress/confidence but is blind to spend, and `ReasoningMonitorService`'s budget-exhaustion check is a crude `>10 reflections && <50% progress` heuristic. Real per-call token usage and cost already flow through `TrackedLlmProvider` and `CostTracking` (2026-03-19, `view_cost_report`). Feed real spent/remaining budget into reflection and the monitor so escalation decisions consider actual cost.

## Acceptance criteria

- [x] Per-task spent tokens / estimated cost and remaining budget (project/task) are exposed to the Kobold's reflection context. (Cost only, as budgets are in dollars: D1 changed.)
- [x] `reflect` can factor budget into its decision (e.g. escalate `NeedsSplit` earlier with evidence "80% budget at 40% progress").
- [x] `ReasoningMonitorService` budget-exhaustion check augmented/replaced with real spend vs. `CostTracking.Budget`, not iteration count.
- [x] No second enforcement path — this is reasoning input; existing budget enforcement stays authoritative.
- [x] Graceful fallback to today's iteration-based behaviour when `CostTracking.Enabled: false`.
- [x] Feature-flagged; default off until measured.
- [x] Test: with a near-exhausted task budget, the monitor flags budget pressure based on real cost, not reflection count.

## Out of scope

- Changing budget *enforcement* (blocking calls) — that logic already exists.
- New pricing/usage storage — reuse `SqlUsageRepository`.

## Human test plan

- [x] Set a low project/task budget, run a task, and confirm reflection/monitor reference real spend and escalate earlier than the old iteration heuristic would. (Live runs 1 and 2.)
- [x] Disable cost tracking and confirm behaviour falls back cleanly. (Live 2026-12-12, below.)

## Implementation plan

Decided in the grill (2026-12-08): a new task budget, else the project's remainder; show the spend and escalate when
it runs ahead of progress; off by default.

1. Birko TASK-1078 (asked of the Birko session): `IUsageRepository.GetTaskSpendAsync`, `CostTrackingService.GetTaskSpendAsync`,
   `BudgetConfiguration.TaskBudgetUsd` (information, never enforced).
2. A Kobold's model calls record its task: `Kobold.AssignTask` sets `TrackedLlmProvider.TaskId` (it was never set).
3. `Services/SpendPressure.cs`: `SpendSnapshot` (spent, budget, scope; `Describe`), `SpendPressure.Assess` (80%+ used and
   plan progress under half that share), `TaskSpend.Measure` / `ReadAsync` (the task budget, else what the project budget
   had left for the task: the budget less the project's other spend; else none).
4. `Reflection:SpendAware` (default off). `DrakeFactory.SpendReaderFor` gives a reader only with it and cost tracking on;
   Drake hands it to each Kobold (`Kobold.SpendReader`, `SpendLookup()` for its own task).
5. `reflect` (`ReflectionTool`'s `spendLookup`): a "Spend:" line in its reply; spend ahead of progress escalates NeedsSplit
   ("Spend ahead of progress: …") unless another reason already escalates; a failed read is left out.
6. The monitor: with a reader, `BudgetConcern` (starting "Budget concern", so a repeat still files `monitor-budget`) in
   place of the reflection-count rule; without one, the rule as before.
7. After the first live run (below): `reflect` raises its spend escalation once per plan (after live run 2: once per
   run still repeated when the task was re-run before Drake answered), and a split, a rewrite onto
   a fresh plan or a reassignment starts the task's spend count again (`TaskRecord.SpendBaselineUsd`, `tasks` column,
   set by `Drake.ResetSpendCountAsync`; a dependency keeps the plan and the count). Spend before the baseline is no
   longer the task's but still used the project's budget.
8. Settings → Budgets: `TaskBudgetUsd` in `budget_settings` (column added to an older table), the service (a PUT without it
   keeps it), REST, and the tab's "Per task" row and field.

## Notes

- Tests: `SpendPressureTests` (30: the rule, the measure, the reader's off cases and live budget, Kobold and Drake wiring,
  reflect's line and escalation, the monitor's concern and fix kind), `BudgetEndpointsTests` (+2), `TaskRefinementTests` (+7), `TaskReassignmentTests` (+2), `budgets.spec.ts` (+1).
- Mutations: 24 (the rule, the measure, the reader, the wiring, reflect, the monitor, the budget store); 23 killed, and the one equivalent (a "budget > 0" guard the 80% test already implies) was removed. The fixes: 14 more (the baseline in the measure, the reader and the store, once per run, the reset on each reshape); three survived at first and were killed by added tests (a baseline above the total, a second reshape, a failed read).
- Suites: .NET 1308/1308 after the fixes; Playwright 220/220.
- A stored budget row from before this has `TaskBudgetUsd` 0 once the column is added, and a stored row wins over
  appsettings: a task budget set only in appsettings is then overridden. Set it in Settings.
- Spend is summed only for calls recorded with the task's id, so usage from before this build counts for no task.
- **Live run 1** (2026-12-08, throwaway daemon, pi-zai priced at $100/$300 per M tokens, $2 task budget): reflect's
  "Spend:" line, its NeedsSplit "Spend ahead of progress" escalations, the monitor's spend-based "Budget concern" and
  Wyvern's splits all worked, and the work finished. Two faults: reflect re-escalated at every reflection (10 in the
  run), and a split task kept its whole spend, so it came back over budget and split again (`backend-1-s1-s1`, …).
  Both fixed in step 7.
- **Live run 2** (2026-12-09, the same set-up, a new project): no cascade; the project completed. Each run raised one
  spend escalation, but a second run of the same task raised one again while Drake was still asking Wyvern, hence once
  per plan (unit-tested, with its two mutants killed). Wyvern twice answered without JSON (NoChange, "the answer held no
  JSON"), so no split ran live this time; the reset after a split is covered by tests. The two new columns were added
  to the older tables at startup (`tasks.SpendBaselineUsd`, `budget_settings.TaskBudgetUsd`).
- **Live run 3** (2026-12-12, cost tracking off, `Reflection:SpendAware` on, four projects): 12 reflections, each
  without a "Spend:" line, no spend escalation, no error; the projects ran as before.
