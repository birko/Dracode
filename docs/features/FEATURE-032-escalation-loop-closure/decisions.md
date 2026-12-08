---
id: FEATURE-032
created: 2026-05-31
---

# Escalation loop closure — feed resolution back to the Kobold — Decisions

> Decision ledger for stakeholders. One state per row. Rows are never deleted.

## Decisions

| ID | Decision | State | Rationale | Date | By | → Tasks |
|----|----------|-------|-----------|------|----|---------|
| D1 | Produce a structured resolution note for each resolved escalation: disposition, what changed, and explicit "don't retry X because Y" guidance | approved | Closes the open feedback loop; built for plan revision (steps kept, steps now, the latest blocker not to retry) | 2026-12-06 | user | TASK-026 |
| D2 | Inject the resolution note into the worker's context on resume, before its next reasoning step | changed | Also a worker still running hears it at its next turn, with its step tracking following the revised plan; a later run hears it in its first prompt or once on resume | 2026-12-06 | user | TASK-026 |
| D3 | Cover all auto-resolved escalation types (revise / refine / reassign) | changed | Only revision changes anything today: refinement applies nothing and reassignment picks no new agent. Revision here; the others once fixed | 2026-12-06 | user | TASK-026, TASK-257, TASK-258 |
| D4 | On reassignment, brief the new specialist on what the previous one tried and why it failed | approved | Moved with the reassignment fix, which must first pick a different specialist | 2026-12-06 | user | TASK-258 |
| D5 | When a human resolves a parked question, carry the human's answer through the same channel | approved | Already built by TASK-022 (a person's answers reach the worker the same way) | 2026-12-06 | user | TASK-022 |
| D6 | Ship behind a feature flag, default on | changed | Default on rather than off: a note costs one message, an open loop costs repeated attempts; the flag turns it off | 2026-12-06 | user | TASK-026 |

**States:** proposed · approved · deferred · changed · removed.
Only `approved` and `changed` generate tasks.

## History log
- 2026-05-31 — feature created from STORY-029; decisions seeded from the story behaviour and TASK-026 acceptance criteria, all proposed pending /feature decide.
- 2026-12-06 — decided while grilling TASK-026: D1, D4, D5 approved; D2, D3, D6 changed. Refinement and reassignment filed as TASK-257 and TASK-258.
- 2026-12-07 — D3: TASK-257 built (refinement proposed by Wyvern, applied by Drake); live test pending a model.
- 2026-12-07 — D4: TASK-258 built (another agent type takes the task, briefed on the earlier attempt); live test pending a model.
- 2026-12-07 — live run: D1, D2, D4 seen working (TASK-026 note heard, TASK-258 reassignment and briefing); D3 partly (TASK-257's refinement answered no_change live, its split not yet seen).
