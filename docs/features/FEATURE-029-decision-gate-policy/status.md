---
id: FEATURE-029
generated: 2026-05-31
---

# Policy-driven decision gates (per-project) — Status

> Auto-generated rollup. PM/stocktaker audience, no code jargon.

**Phase:** building

## Decisions at a glance

| State | Count |
|-------|-------|
| ✅ approved | 3 |
| ✏️ changed | 2 |
| ⏸️ deferred | 0 |
| ❌ removed | 0 |
| 💭 proposed (undecided) | 0 |

## Build progress

1 / 2 tasks done.

| Task | Status |
|------|--------|
| Each project can choose when a person decides instead of the agents: by task priority, by the agent's confidence, how many questions agents may ask, and how long a waiting decision lasts (TASK-023) | ✅ done |
| A person approves a revised plan or a refined task before it is applied (TASK-255) | ⬜ todo |

## What can be tested now

In a project's Settings tab, "When you decide" shows each choice and whether it follows the server's default. Change
one, reload, and it stays; set it back to the default and the server's value applies again. The same choices are
available through the API and by asking Dragon's Warden.

## Prototype

Pending — backlog item; prototype decision deferred (the work is being built directly from the decisions).

## Next step

TASK-255: approval cards for plan revisions and task refinements.
