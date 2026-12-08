---
id: FEATURE-029
created: 2026-05-31
---

# Policy-driven decision gates (per-project) — Decisions

> Decision ledger for stakeholders. One state per row. Rows are never deleted.

## Decisions

| ID | Decision | State | Rationale | Date | By | → Tasks |
|----|----------|-------|-----------|------|----|---------|
| D1 | Add a per-project decision-gate policy stored alongside the project's other settings, following the existing config layering | changed | Stored as a project column (projects are database rows now), read live at each escalation; a server-wide default in `KoboldLair:DecisionGate` with per-project overrides (an unset knob inherits); changed by REST, a Warden tool and the workspace Settings tab | 2026-12-06 | user | TASK-023 |
| D2 | Provide knobs: critical-tasks-require-approval, plan-revision approval, task-refinement approval, confidence threshold, allow-ask-human, max questions per task, decision timeout | changed | "Critical tasks" became "a person decides escalations on tasks at priority ≥ X" (or off); the confidence threshold sends an escalation whose latest reflection is below it to a person; either knob suffices, for every escalation kind; the timeout covers parked escalations and ask_human questions, never approval or review cards; plan-revision and task-refinement approval need a new kind of approval card and moved to TASK-255 | 2026-12-06 | user | TASK-023, TASK-255 |
| D3 | The supervisor consults the policy before choosing auto-resolve vs. routing to a human | approved | The policy must actually drive the routing decision | 2026-12-06 | user | TASK-023 |
| D4 | Empty/missing policy means exactly today's behaviour, proven by a regression test | approved | No regression: autonomy stays the default | 2026-12-06 | user | TASK-023 |
| D5 | Policy changes apply to new situations only and never retroactively unpark already-waiting tasks | approved | Avoid surprising mid-flight behaviour changes | 2026-12-06 | user | TASK-023 |

**States:** proposed · approved · deferred · changed · removed.
Only `approved` and `changed` generate tasks.

## History log
- 2026-05-31 — feature created from STORY-026; decisions seeded from the story's policy-knob bullets and its single task file (TASK-023 policy model + enforcement).
- 2026-12-06 — grilled with the user at TASK-023's start: D1 and D2 changed (storage and layering; the knobs' exact meaning; revision/refinement approval split into TASK-255), D3–D5 approved.
- 2026-12-07 — D2: TASK-255 built (plan-revision and task-refinement approval cards: Apply, Reject, Ask for another proposal; a timeout applies); live test pending a model.
- 2026-12-07 — live run: TASK-255's cards shown and applied; a race in "Ask for another proposal" found and fixed as TASK-260.
