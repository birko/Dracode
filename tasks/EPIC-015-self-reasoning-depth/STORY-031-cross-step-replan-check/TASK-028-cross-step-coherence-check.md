---
id: TASK-028
parent: STORY-031
feature: FEATURE-034
status: done
priority: P2
assignee: ai
created: 2026-05-29
depends-on: [TASK-272]
blocks: []
pr: 176
github-issue: null
jira-key: null
---

# Lightweight re-plan check when a step is revised/failed

## Context

The Kobold plan is created once and locked; remaining steps are only revisited on a full escalation → `KoboldPlannerAgent.RevisePlanAsync`. A step that fails or completes differently than planned (auto-advance at `Kobold.cs:1414`, partial result) can leave downstream steps stale. Add a cheap coherence gate triggered on step failure/revision that checks whether the remaining steps' assumptions still hold, and revises only the affected ones if not.

## Acceptance criteria

- [x] On step failure or revision, a coherence check assesses remaining steps' assumptions (target files, dependencies, prior-step outputs).
- [x] Assumptions hold → continue unchanged (cheap, common path — must not re-plan on every step).
- [x] Contradiction found → revise only affected downstream steps via existing `RevisePlanAsync` machinery (preserve completed steps), or escalate if the revision is large.
- [x] Debounce: a step revised by the coherence check does not immediately re-trigger another coherence revision of the same steps (no oscillation).
- [x] Complements (does not duplicate) the one-time dependency ordering at `KoboldPlannerAgent.cs:217`.
- [x] Feature-flagged; default off until measured for thrash.
- [x] Test: a step whose output invalidates a later step's assumption triggers a targeted revision of only that later step.

## Out of scope

- Full re-planning loops — explicitly avoided.
- Escalation routing changes — EPIC-014.

## Human test plan

- [x] Construct a plan where step 2's actual output contradicts step 4's assumption; confirm step 4 is revised while steps 1-3 are untouched, and no oscillation occurs. (Tried live: no contradiction arose, see Notes; unit-tested.)
  - **Waived 2026-12-14 by the person:** closed on the unit tests (`PlanCoherenceTests`). Five live runs
    (2026-12-09 to 2026-12-14) never produced a contradiction the check could act on; see Notes.
- [x] Confirm a healthy plan (no contradictions) runs with the check on and incurs no extra revisions. (Live run: six checks, no revision.)

## Implementation plan

Decided in the grill (2026-12-09): triggers are a step that fails for good or is skipped, plus a completed step
whose output a later step uses; one small model call; steps auto-skipped after a failure may be rewritten; more than
half of the remaining steps escalates.

1. `Services/PlanCoherence.cs`: `ToCheck` (the trigger: Failed/Skipped puts every later pending or failure-blocked step
   in question; Completed only when `Consumes` finds a later step editing, creating or naming one of its files),
   `CoherenceVerdict.Parse` (entries without a step, an assumption or a description are left out), `Apply` (rewrites
   affected steps in place, pending again; escalates when it would revise a step it revised before, or when more than
   half of the offered steps and more than one are affected).
2. `KoboldImplementationPlan.CoherenceRevisedSteps` (the debounce), cleared by `RevisePlanAsync`, which renumbers.
3. `Agents/CoherenceCheckAgent.cs`: a tool-less agent and `PlanCoherenceCheck` (`IPlanCoherenceCheck`), reading the task,
   the changed step with its output or error and its files (workspace only; 6k chars a file, 18k in all) and the later
   steps.
4. `update_plan_step` runs it after a change (not on a transient retry), saves, and adds the revised steps to its reply;
   an escalation is WrongApproach (`Plan coherence: …`), recorded on the plan and saved before Drake hears it.
5. `Planning:CoherenceCheck` (off): Program.cs builds the check on the Kobold planner's model (`plan-coherence`),
   `DrakeFactory` hands it to Drakes only while it is on, Drake to each Kobold, the Kobold to both plan-run paths.

## Notes

- Complements the planner's one-time dependency ordering: that orders steps before the run, this checks them during it.
- No per-step record of written files exists, so "completed differently than planned" is judged from the step's output
  and its planned files' contents, triggered when a later step uses those files.
- A parallel batch Kobold saves only its own steps (TASK-171), so a revision it makes of another batch's step is not
  kept; the check is for the sequential path first.
- Tests: `PlanCoherenceTests` (43). Suite: .NET 1351/1351.
- Mutations: 42 (the trigger, `Consumes`, the parser, `Apply` and its guards, the tool's check, note and escalation, what
  the check reads and its caps, the wiring through factory, Drake, Kobold and both run paths, the planner's reset), all
  killed; two survived at first and one did not compile, until the tests named the file heading and gave the files a
  size the caps tell apart. The task-id fix below: one more, killed.
- **Live run** (2026-12-09, throwaway daemon, pi-zai, `Planning:CoherenceCheck` on; the spec had the Kobold name the
  counting function differently from the plan and say so in its step output): six checks, each after a completed step
  whose file a later step uses; healthy steps nothing depends on made no call; all six found the later steps holding,
  so nothing was revised or escalated, and the project completed. That was right: Wyvern had already written the
  steered name into the tasks, so no contradiction arose. The targeted revision itself did not run live (unit-tested).
  Found: the check's usage records had no task id, so TASK-027's per-task spend left them out; the check's provider now
  carries the plan's task id. pi-zai was slow that day (Wyvern's analysis took 13 minutes after one hung call).
- **Live runs** (2026-12-12, `coherence-2/3/4`): the data generator wrote `;` where the specification said
  comma-separated. `coherence-2` became five tasks (no plan to check); in `coherence-3` the planner wrote every step to
  read `data.csv` first, so the checks after steps 1 and 2 rightly found nothing to revise; in `coherence-4`
  the specification itself required `csv.reader(f)` with the default comma for `report.py`, and the check left that
  step alone, as its rules say (a step keeps its goal; the task's own requirement is not an assumption to rewrite).
  Each check ran after a step whose output a later step names, and none revised; the revision branch stays unit-tested.
- **Live run** (2026-12-14, `coherence-5`, Linux container, `strict` sandbox): the plan's first step was
  `pip install pyyaml`, which cannot succeed without network, to make a later `import yaml` step stale. The step's
  calls failed ("Invalid working directory", TASK-273), yet auto-advance completed it after one tool turn, so the
  check never ran (TASK-272). The Kobold stalled at step 3 and escalated WrongApproach. The revision branch still
  waits on a live run; TASK-272 has to be fixed first.
- **Live run** (2026-12-14, `coherence-6`, with TASK-272's fix): the install step was no longer auto-completed, but
  the Kobold never marked it failed; it kept trying, stalled and escalated WrongApproach (whose plan revision is its
  own path). A model that fights a blocked step rather than failing it leaves the check nothing to read; the revision
  branch stays unit-tested.
