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

0 / 3 tasks done (all three built, waiting on their live tests).

- TASK-026 — Feed escalation resolution back into Kobold context — verify (needs a run with a model)
- TASK-257 — A task refinement changes the task it was asked for — verify (needs a run with a model)
- TASK-258 — A WrongAgentType escalation hands the task to a different agent type — verify (needs a run with a model)

## What can be tested now
When a plan is revised because a worker said its approach was wrong, the worker is told what was kept, what the steps
are now and what not to try again, at once if it is still running, otherwise when it next starts. Seeing it needs a
run with a model.

When a worker says its task is too big, needs something else first, or cannot be done as written, the planner now
splits it, adds what it waits on, rewrites it or drops it, and the worker is told why. When a worker says it is the
wrong kind of specialist, another kind takes the task over, told what the first one did and where it got stuck; after
two hand-overs a person decides. Seeing these also needs a run with a model.

## Prototype
Pending — backlog item; prototype decision deferred to /feature decide.

## Next step
Run the live tests of TASK-026, TASK-257 and TASK-258 with a model; then the feature's review gate.
