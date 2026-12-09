---
id: FEATURE-033
generated: 2026-05-31
---

# Budget- and cost-aware reflection — Status

> Auto-generated rollup. PM/stocktaker audience, no code jargon.

**Phase:** building

## Decisions at a glance

| State | Count |
|-------|-------|
| ✅ approved | 5 |
| ✏️ changed | 1 |
| ⏸️ deferred | 0 |
| ❌ removed | 0 |
| 💭 proposed (undecided) | 0 |

## Build progress

0 / 1 tasks done (built; a live run with a model is pending).

- TASK-027 — Surface real token/cost spend into reflect tool & monitor — verify

## What can be tested now
With `KoboldLair:Reflection:SpendAware` on and cost tracking on, an agent's reflection shows what its task has spent of its budget, and an agent spending well ahead of its progress is asked to split the task. Settings → Budgets has a new "Per task" budget, shown and saved but never enforced.

## Prototype
Pending — backlog item; prototype decision deferred to /feature decide.

## Next step
Run TASK-027's human test with a real model and a low task budget; then mark it done.
