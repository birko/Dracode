---
id: FEATURE-034
generated: 2026-05-31
---

# Cross-step coherence re-plan check — Status

> Auto-generated rollup. PM/stocktaker audience, no code jargon.

**Phase:** building

## Decisions at a glance

| State | Count |
|-------|-------|
| ✅ approved | 4 |
| ✏️ changed | 1 |
| ⏸️ deferred | 0 |
| ❌ removed | 0 |
| 💭 proposed (undecided) | 0 |

## Build progress

0 / 1 tasks done (built; a live run with a model is pending).

- TASK-028 — Lightweight re-plan check when a step is revised/failed — verify

## What can be tested now
With `KoboldLair:Planning:CoherenceCheck` on, when an agent's step fails, is skipped, or finishes with output a later step uses, a quick check rewrites only the later steps that no longer fit, and tells the agent which; a change too large goes to the usual plan revision.

## Prototype
Pending — backlog item; prototype decision deferred to /feature decide.

## Next step
Run TASK-028's human test with a real model; then mark it done.
