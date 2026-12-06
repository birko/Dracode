---
id: TASK-023
parent: STORY-026
feature: FEATURE-029
status: done
priority: P2
assignee: ai
created: 2026-05-29
depends-on: [TASK-020]
blocks: []
pr: null
github-issue: null
jira-key: null
---

# DecisionGatePolicy config + enforcement in escalation routing

## Context

TASK-020 implements the `HumanDecisionRequired` branch but with a test trigger. This task adds the per-project `DecisionGatePolicy` (in `projects.json` under the project, alongside `security`/`agents`) and makes `Drake.HandleEscalationAsync` consult it to decide auto-resolve vs. human gate. Defaults must preserve today's fully-autonomous behaviour.

## Acceptance criteria

- [x] `DecisionGatePolicy` model + (de)serialization in the project config, following the existing config-layering precedence.
- [x] Knobs: `criticalTasksRequireApproval`, `planRevisionApproval`, `taskRefinementApproval`, `humanDecisionConfidenceThreshold`, `allowAskHuman`, `maxQuestionsPerTask`, `decisionTimeoutMinutes`.
- [x] `HandleEscalationAsync` consults the policy to choose between auto-resolve and `HumanDecisionRequired`.
- [x] Empty/missing policy === current behaviour (regression test proving an escalation auto-resolves exactly as today).
- [x] `criticalTasksRequireApproval: true` parks a Critical-priority task's escalation (test).
- [ ] ~~`planRevisionApproval` / `taskRefinementApproval`~~ moved to TASK-255 (decided 2026-12-06).
- [x] Policy changes apply to new escalations only; already-parked tasks are unaffected.

## Out of scope

- Dragon UI for editing the policy (can be done via config/existing tools initially).
- Answering decisions in Dragon — TASK-024.

## Human test plan

- [ ] With default policy, run a task that escalates and confirm it auto-resolves (no behaviour change).
- [ ] Enable `criticalTasksRequireApproval`, run a Critical task that escalates, confirm it parks.
- [ ] ~~Enable `planRevisionApproval`…~~ moved to TASK-255.

## Implementation plan

Grilled with the user 2026-12-06 (FEATURE-029: D1, D2 changed; D3–D5 approved).

- **Storage.** A `DecisionGate` JSON column on the project, read live at each escalation, as the lifecycle switch is.
  It is changed by `PATCH /api/v1/projects/{id}/decision-gate` (owner-scoped, like `/lifecycle`), a Warden tool and
  the workspace Settings tab.
- **Layering.** A server-wide default lives in `KoboldLair:DecisionGate` (appsettings), with per-project overrides: an
  unset project knob inherits the default, and unset everywhere means today's behaviour. The Settings tab shows an
  inherited knob as "server default (value)". There is no admin editor for the default yet.
- **Knobs.**
  - **Priority:** a person decides escalations on tasks at priority ≥ X (Critical, High, Normal, Low, or off).
  - **Confidence:** an escalation whose latest reflection reports confidence below the threshold goes to a person.
    Escalations with no reflection are unaffected.
  - Either knob suffices, and both cover every escalation kind.
  - **Ask-human:** allow or disallow, and the per-task question cap (the existing `IAskHumanPolicy` hook).
  - **Timeout:** minutes after which a parked escalation (automatic route) or an `ask_human` question ("no answer,
    timed out") expires. Approval and review cards never time out.
- **Split out.** Plan-revision and task-refinement approval need a new kind of approval card (today's approval cards
  always mean the acceptance check), so they are TASK-255.
- **Scope of a change.** A changed policy applies to new escalations only; waiting tasks stay as they are.

## Notes

- **Done 2026-12-06.**
  - **Policy.** `DecisionGatePolicy` (`Models/Projects`): five nullable knobs (null inherits), `GatePriority` with an
    explicit `Off`, `Effective(project, serverDefault)`.
  - **Gate.** `DecisionGate` (`Services`) is both Drake hooks. A policy that cannot be read keeps the automatic
    behaviour.
  - **Questions.** `AskHumanLimits` gained `Timeout`, which `Drake.AskHumanAsync` gives a parked question.
  - **Storage.** `Project.DecisionGate` lives in a nullable `DecisionGateJson` column, added to an older table by
    column repair. A policy with no knob set is stored as none.
  - **Server default and wiring.** `KoboldLairConfiguration.DecisionGate` is the server default. `Program.cs` sets the
    gate as `DrakeFactory.DispositionPolicy` / `AskHumanPolicy`, reading the project live.
  - **REST.** `DecisionGateEndpoints`: GET / PATCH `/api/v1/projects/{id}/decision-gate`, owner-scoped. In a PATCH, an
    absent knob stays, null clears it, a value sets it; anything else is a 400 and changes nothing.
  - **Warden.** The `decision_gate` tool (status / set / clear), in the receipt tables as a read for `status`.
  - **Settings tab.** "When you decide" (`kobold-decision-gate-panel`): each select's first option is "Server default
    (value)". A refused change puts the select back, synced from the state after each draw (the human-facing bug the
    Playwright refusal test caught).
  - **Records.** FEATURE-029: D1 and D2 changed, D3–D5 approved. TASK-255 is filed for revision and refinement approval.
- **Tests.**
  - `DecisionGateTests` (18, the restart round trip included).
  - `EscalationToHumanTests` (+3): a question's timeout; Critical parks and Normal stays automatic; an empty gate is
    today (D4).
  - `DecisionGateEndpointsTests` (9).
  - `DecisionGateToolTests` (9).
  - `decision-gate.spec.ts` (2).
  - Mutations, 10, each killed. One survived at first, the column write, because the repository cache hid it; the
    restart round trip now catches it.
  - .NET full suite 1103/1103; Playwright 213/213.
- **Human test.** Run 2026-12-06 in Chrome on a throwaway daemon (Testing, scratch home and database, server default
  "High and above" and a 60-minute timeout), through the daemon's own token.
  - The Settings tab showed every knob as "Server default (…)".
  - Priority set to Off, then Critical, and "may ask" set to No: each was stored (read back over REST) and came back
    after a reload.
  - Priority returned to the server default: stored as unset, effective "High" again, and "No" kept.
  - Real escalations parking are covered by the Drake tests with the real gate, as agreed.
- **Found, filed.** TASK-256: the dock throws "WebSocket is not open" while its socket is down, and shows only
  "reconnecting…" when Dragon cannot start.
