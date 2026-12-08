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

2 / 3 tasks done (TASK-026 and TASK-258 confirmed in a live run; TASK-257 partly).

- TASK-026 — Feed escalation resolution back into Kobold context — done
- TASK-257 — A task refinement changes the task it was asked for — verify (its split has not run live yet)
- TASK-258 — A WrongAgentType escalation hands the task to a different agent type — done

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
See TASK-257's split happen in a live run; then the feature's review gate.
