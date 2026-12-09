---
id: FEATURE-034
created: 2026-05-31
---

# Cross-step coherence re-plan check — Decisions

> Decision ledger for stakeholders. One state per row. Rows are never deleted.

## Decisions

| ID | Decision | State | Rationale | Date | By | → Tasks |
|----|----------|-------|-----------|------|----|---------|
| D1 | Trigger a coherence check only when a step fails or is revised, assessing whether remaining steps' assumptions still hold | changed | Also a completed step whose output a later step uses (it edits, creates or names one of its files), which catches a step that finished differently than planned; a step nothing depends on costs no call. Judged by one small call on the planner's model | 2026-12-09 | user | TASK-028 |
| D2 | Default to "continue unchanged" unless a concrete contradiction is found — a cheap gate, not a re-planning loop | approved | The check names only steps its evidence contradicts; an empty answer, or no usable answer, leaves the plan as planned | 2026-12-09 | user | TASK-028 |
| D3 | On contradiction, revise only the affected downstream steps (preserving completed work), or escalate if the change is large | approved | Affected steps are rewritten in place (completed and earlier steps untouched); steps auto-skipped after a failure may be rewritten to run without the failed output. More than half of the remaining steps (and more than one) escalates WrongApproach, the existing whole-plan revision | 2026-12-09 | user | TASK-028 |
| D4 | Debounce so a step revised by the check can't immediately re-trigger another revision of the same steps | approved | A step the check revised is never revised by it again: a second contradiction escalates. Forgotten when the whole plan is revised, which renumbers the steps | 2026-12-09 | user | TASK-028 |
| D5 | Ship behind a feature flag, default off until measured for thrash | approved | `KoboldLair:Planning:CoherenceCheck`, off by default | 2026-12-09 | user | TASK-028 |

**States:** proposed · approved · deferred · changed · removed.
Only `approved` and `changed` generate tasks.

## History log
- 2026-05-31 — feature created from STORY-031; decisions seeded from the story behaviour and TASK-028 acceptance criteria, all proposed pending /feature decide.
- 2026-12-09 — decided while grilling TASK-028: D1 changed (completed steps whose output is used are checked too), D2–D5 approved. Built in TASK-028.
