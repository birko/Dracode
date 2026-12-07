---
id: FEATURE-032
generated: 2026-05-31
---

# Escalation loop closure — feed resolution back to the Kobold — Status

> Auto-generated rollup. PM/stocktaker audience, no code jargon.

**Phase:** building

## Decisions at a glance

| State | Count |
|-------|-------|
| ✅ approved | 3 |
| ✏️ changed | 3 |
| ⏸️ deferred | 0 |
| ❌ removed | 0 |
| 💭 proposed (undecided) | 0 |

## Build progress

0 / 3 tasks done (TASK-026 built, waiting on its live test).

- TASK-026 — Feed escalation resolution back into Kobold context — verify (needs a run with a model)
- TASK-257 — A task refinement changes the task it was asked for — todo
- TASK-258 — A WrongAgentType escalation hands the task to a different agent type — todo

## What can be tested now
When a plan is revised because a worker said its approach was wrong, the worker is told what was kept, what the steps
are now and what not to try again, at once if it is still running, otherwise when it next starts. Seeing it needs a
run with a model.

## Prototype
Pending — backlog item; prototype decision deferred to /feature decide.

## Next step
Run TASK-026's live test with a model; then TASK-257 (refinement) and TASK-258 (reassignment).
