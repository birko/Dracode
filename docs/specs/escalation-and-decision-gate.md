---
area: escalation-and-decision-gate
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/DecisionGateEndpoints.cs
  - DraCode.KoboldLair.Server/Services/ReasoningMonitorService.cs
  - DraCode.KoboldLair/Agents/Tools/DecisionGateTool.cs
  - DraCode.KoboldLair/Agents/Tools/ReflectionTool.cs
  - DraCode.KoboldLair/Models/Agents/EscalationResolutionNote.cs
  - DraCode.KoboldLair/Models/Projects/DecisionGatePolicy.cs
  - DraCode.KoboldLair/Models/Tasks/ChangeProposal.cs
  - DraCode.KoboldLair/Models/Tasks/EscalationRouting.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.Attempts.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.Hold.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.Proposals.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.Reassignment.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.Refinement.cs
  - DraCode.KoboldLair/Orchestrators/EscalationRouter.cs
  - DraCode.KoboldLair/Services/DecisionGate.cs
  - DraCode.KoboldLair/Services/ReflectionBlockers.cs
  - DraCode.KoboldLair/Services/SpendPressure.cs
shaped-by: [FEATURE-017, FEATURE-027, FEATURE-029, FEATURE-032, FEATURE-033, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Escalation and decision gate

## Purpose

Kobolds (the worker agents) assess their own progress, and a monitor watches them. When a task is stuck, unsuitable or too costly, an escalation is raised and either answered automatically (a revised plan, a refined task, another agent type) or put to a person. The decision gate is the per-project setting of when a person decides. Project owners, the task supervisors (Drakes), the planner and Wyvern (the project analyzer) depend on it.

## Requirements

### Requirement: Reflection record

The system SHALL give a Kobold working an implementation plan a `reflect` tool that records its progress, confidence, decision and optional blockers on the plan for the current step, and answers with the plan's progress. Progress and confidence SHALL be whole numbers; `80`, `80.0` and `"80"` are the same.

#### Scenario: A normal reflection

- **Given** a run on step 2 of a plan
- **When** the Kobold reflects with progress 40, confidence 70 and decision `continue`
- **Then** the entry is stored on the plan and the reply names step 2, the plan progress, 40% and 70%

#### Scenario: A value that is no whole number

- **Given** a run with a plan
- **When** the Kobold reflects without `confidence_percent`, or with `"high"`
- **Then** the reply is an error naming that argument, nothing is recorded and nothing escalates

### Requirement: Empty blockers

The system SHALL treat a blocker that only says there is none (`None`, `n/a`, `nothing`, `no blockers`, `no blockers so far`, dashes, or such a word followed by punctuation) as no blocker, when storing a reflection and when reading older ones.

#### Scenario: A filled-in none

- **Given** a Kobold with nothing in its way
- **When** it reflects with blockers `None - carrying on`
- **Then** the reflection is stored with no blocker

#### Scenario: A real blocker that starts with none

- **Given** a Kobold whose tests fail
- **When** it reflects with blockers `None of the tests pass`
- **Then** the blocker is stored as written

### Requirement: Explicit escalation

The system SHALL raise an escalation when a Kobold reflects with decision `escalate`, of the type it names: `task_infeasible`, `missing_dependency`, `needs_split`, `wrong_approach` or `wrong_agent_type`. With no recognised type it SHALL be a wrong-approach escalation.

#### Scenario: A named type

- **Given** a Kobold that finds its task too big
- **When** it reflects with decision `escalate` and type `needs_split`
- **Then** a NeedsSplit escalation is stored on the plan and routed, and the reply says it was raised

#### Scenario: No type

- **Given** a run with a plan
- **When** it reflects with `escalate` and no type
- **Then** the escalation is WrongApproach

### Requirement: Low-confidence escalation

The system SHALL raise an escalation when a reflection's confidence is below `KoboldLair:Reflection:EscalationConfidenceThreshold` (default 30, held within 1 to 100), of the type the Kobold named or else WrongApproach.

#### Scenario: Below the threshold

- **Given** the default threshold
- **When** a Kobold reflects `continue` with confidence 25
- **Then** a WrongApproach escalation is raised

#### Scenario: At the threshold

- **Given** the default threshold
- **When** a Kobold reflects `continue` with confidence 30
- **Then** confidence raises no escalation

### Requirement: Stalled-progress escalation

The system SHALL raise a WrongApproach escalation when the last `StallDetectionCount` reflections on the same step (default 3) end no higher than they began. A step reported at 100% SHALL NOT count as stalled.

#### Scenario: Flat progress

- **Given** two reflections on step 3 at 40%
- **When** a third on step 3 reports 40%
- **Then** a WrongApproach escalation says progress stalled

#### Scenario: Flat at the end

- **Given** two reflections on step 3 at 100%
- **When** a third reports 100%
- **Then** no stall is raised

### Requirement: Reflection switched off

The system SHALL raise no reflection escalation and run no reasoning monitor check while `KoboldLair:Reflection:Enabled` is false. It is true by default. Reflections SHALL still be recorded.

#### Scenario: Off

- **Given** `Enabled` is false
- **When** a Kobold reflects with confidence 5
- **Then** the reflection is stored and no escalation is raised

### Requirement: Reasoning monitor

The system SHALL check every working Kobold that has a plan each `MonitorIntervalSeconds` (default 45, at least 5) and raise escalations of its own. Kobolds of a task that waits on a person or on an escalation SHALL be left alone.

#### Scenario: A parked task

- **Given** a Kobold whose task waits on a person
- **When** the monitor runs
- **Then** it raises nothing for that Kobold

### Requirement: No-step-progress alert

The system SHALL raise a WrongApproach alert when a run has finished no step for `NoProgressTimeoutMinutes` (default 10) while its model still answers. The time SHALL count from the later of the last finished step and the start of the run.

#### Scenario: Busy without progress

- **Given** a run started 12 minutes ago with no step finished, and a model reply 1 minute ago
- **When** the monitor runs
- **Then** an alert says there was no step progress for 12 minutes

#### Scenario: A resumed run

- **Given** a plan whose last step finished yesterday and a run started 1 minute ago
- **When** the monitor runs
- **Then** no such alert is raised

### Requirement: Repeated-blocker alert

The system SHALL raise a WrongApproach alert when each of the plan's last `StallDetectionCount` reflections (default 3) reports the same real blocker, ignoring case.

#### Scenario: Three times the same

- **Given** three reflections in a row with blocker `port 5432 refused`
- **When** the monitor runs
- **Then** an alert names that blocker

#### Scenario: A break in the run

- **Given** the middle one of the three has no real blocker
- **When** the monitor runs
- **Then** no alert is raised

### Requirement: Repeated-log-line alert

The system SHALL raise a WrongApproach stuck-loop alert when the same entry containing `created` or `write_file` appears in the plan's execution log `MaxFileWriteRepetitions` times or more (default 3).

#### Scenario: The same entry three times

- **Given** a plan log holding one such entry three times
- **When** the monitor runs
- **Then** an alert says a stuck loop was detected

### Requirement: Reflection-count budget alert

With no task spend to read, the system SHALL raise a NeedsSplit alert when a plan has more than 10 reflections, under 50% of its steps completed and a latest confidence under 50%.

#### Scenario: Many reflections, little done

- **Given** 11 reflections, 1 of 4 steps completed and confidence 45%
- **When** the monitor runs
- **Then** a NeedsSplit alert starting `Budget concern` is raised

### Requirement: Monitor alert spacing

The system SHALL NOT raise a monitor alert of a type that the monitor already raised on the same plan within the last 5 minutes.

#### Scenario: A second one soon after

- **Given** a WrongApproach monitor alert 2 minutes ago
- **When** another WrongApproach condition holds
- **Then** no second alert is raised

### Requirement: Repeated monitor alert files a fix task

The system SHALL ask for a fix task, besides routing the alert, when the monitor raises a kind of alert the plan already holds. The kinds are `monitor-stuck-loop`, `monitor-stalled`, `monitor-repeated-blocker` and `monitor-budget`. A project with the lifecycle layer off SHALL get none.

#### Scenario: The second stall

- **Given** a plan with an earlier no-step-progress alert, lifecycle layer on
- **When** the monitor raises the same kind again
- **Then** a `monitor-stalled` fix task is filed and the alert is routed

### Requirement: Monitor alert routing

The system SHALL hand a monitor alert to the supervisor holding its task. When none holds it, it SHALL look three times in all, 30 seconds apart, then log a warning and route nothing.

#### Scenario: No supervisor holds the task

- **Given** no supervisor of the project holds the task
- **When** an alert is raised
- **Then** after three looks it is logged and stays only on the plan

### Requirement: Spend-aware reflection

The system SHALL use a task's real spend only when `KoboldLair:Reflection:SpendAware` (default off) and cost tracking are both on. The reflect reply then SHALL show the spend. It is measured against `TaskBudgetUsd` when set, else against what the project budget had left for the task.

#### Scenario: A task budget

- **Given** spend-aware on, a task budget of $10 and $4 spent at 25% progress
- **When** the Kobold reflects
- **Then** the reply says 40% of the task budget is used, $4.00 of $10.00

#### Scenario: Neither budget set

- **Given** spend-aware on and no task or project budget
- **When** the Kobold reflects
- **Then** the reply shows the amount spent and says there is no budget, and spend escalates nothing

### Requirement: Spend ahead of progress

With spend-aware reflection on, the system SHALL raise a NeedsSplit escalation when at least 80% of the budget is used and plan progress is under half the used share. `reflect` SHALL raise it at most once per plan and only when nothing else escalated; the monitor SHALL use this rule instead of the reflection count.

#### Scenario: Ahead

- **Given** 84% of the budget used at 25% plan progress
- **When** the Kobold reflects with good confidence
- **Then** a NeedsSplit escalation carries the spend as evidence

#### Scenario: In step

- **Given** 84% used at 50% progress
- **When** the Kobold reflects
- **Then** spend raises nothing

### Requirement: Escalation holds a running task

The system SHALL stop a running task before settling an escalation on it: the run stops at its next turn boundary, and is cancelled if it has not stopped after 5 minutes. The escalation is settled next. A task left neither waiting, finished nor running SHALL then return to the queue to resume.

#### Scenario: A plan revision

- **Given** a running task whose Kobold escalates WrongApproach
- **When** the run has stopped and the plan was revised
- **Then** the task is unassigned and its next run works the revised plan

#### Scenario: A run that does not stop

- **Given** a held task still running after 5 minutes
- **When** the wait ends
- **Then** the run is cancelled and the escalation is settled

### Requirement: Dropped escalations

The system SHALL drop an escalation, changing no plan or task, when its task is already Done, finishes before its run stops, or has another escalation being settled. An escalation on a task already waiting on a person SHALL be closed the same way.

#### Scenario: A finished task

- **Given** a task that is Done
- **When** a late escalation arrives
- **Then** it is resolved as dropped and nobody is notified

#### Scenario: A parked task

- **Given** a task waiting on a person's decision
- **When** another escalation arrives
- **Then** it is resolved as `Already awaiting a human decision` and the task keeps its one decision

### Requirement: Decision gate defaults

The system SHALL take each gate setting from the project, else from the server's `KoboldLair:DecisionGate`. With a setting absent in both, escalations are automatic, questions are allowed without a cap, nothing times out and changes need no approval. The gate SHALL be read afresh at each escalation and question.

#### Scenario: Nothing set

- **Given** a project and server with no gate settings
- **When** a Kobold escalates
- **Then** the automatic route runs

#### Scenario: A project turning the default off

- **Given** a server default of `High` and a project set to `Off`
- **When** a Critical task escalates
- **Then** priority does not send it to a person

### Requirement: Person decides by priority or confidence

The system SHALL send an escalation of any type to a person when its task's priority is at or above `personDecidesFromPriority`, or when its latest reflection's confidence is below `personDecidesBelowConfidence` (0 is off). Either SHALL be enough.

#### Scenario: By priority

- **Given** the gate at `High`
- **When** a Critical task escalates
- **Then** the task waits on an escalation card

#### Scenario: By confidence

- **Given** the gate at confidence 50 and no priority
- **When** an escalation's latest reflection says 40%
- **Then** the task waits on an escalation card

#### Scenario: Neither

- **Given** the gate at `High` and no confidence
- **When** a Normal task escalates
- **Then** the automatic route runs

### Requirement: Question limits

The system SHALL apply the gate to a Kobold's questions: `allowAskHuman` false refuses them, and `maxQuestionsPerTask` above 0 limits how many a task may ever ask; 0 is no cap.

#### Scenario: Questions off

- **Given** `allowAskHuman` is false
- **When** a Kobold asks a person
- **Then** the question is refused and the task goes on

#### Scenario: The cap is reached

- **Given** a cap of 2 and a task that asked twice
- **When** it asks again
- **Then** the question is refused, naming the limit

### Requirement: Decision timeout

The system SHALL give escalations sent to a person by the gate, questions and proposed changes a timeout of `decisionTimeoutMinutes`; 0 waits until answered. An escalation that times out SHALL take its automatic route and a proposed change SHALL be applied.

#### Scenario: A proposal times out

- **Given** a timeout of 60 minutes and a plan revision waiting for approval
- **When** 60 minutes pass unanswered
- **Then** the revision is applied and the task returns to the queue

#### Scenario: No timeout

- **Given** a timeout of 0
- **When** an escalation waits on a person
- **Then** it waits until answered

### Requirement: Read the gate over REST

The system SHALL answer `GET /api/v1/projects/{id}/decision-gate` with the project's own settings (`overrides`), the server default (`serverDefault`) and the policy in force (`effective`). A project the caller may not see SHALL read as 404.

#### Scenario: The owner

- **Given** a project with only `maxQuestionsPerTask` 3 set
- **When** its owner reads the gate
- **Then** `overrides` holds 3 with every other setting null, and `effective` merges it with the server default

#### Scenario: Someone else's project

- **Given** a caller who neither owns the project nor may view all
- **When** they read its gate
- **Then** the answer is 404

### Requirement: Change the gate over REST

The system SHALL let a caller with permission to manage projects change the gate with `PATCH /api/v1/projects/{id}/decision-gate`: a value sets a setting and `null` makes it inherit. A setting left out SHALL be kept, except `planRevisionApproval` and `taskRefinementApproval`, which are cleared when left out.

#### Scenario: Setting one and clearing another

- **Given** a project with a timeout of 60 and no cap
- **When** PATCH sends `{"maxQuestionsPerTask": 5, "decisionTimeoutMinutes": null}`
- **Then** the cap is 5, the timeout follows the server default, and the reply shows the new gate

#### Scenario: An approval setting left out

- **Given** a project with `planRevisionApproval` true
- **When** PATCH sends only `{"maxQuestionsPerTask": 5}`
- **Then** the project's `planRevisionApproval` is null

### Requirement: Gate PATCH refusals

The system SHALL answer 400 with a reason and store nothing when a gate PATCH is not a JSON object, names an unknown setting, or gives a number out of range: confidence outside 0 to 100, or a negative cap or timeout.

#### Scenario: An unknown setting

- **Given** any project the caller owns
- **When** PATCH sends `{"color": 1}`
- **Then** the answer is 400 and lists the settings

#### Scenario: One bad value among good ones

- **Given** any project the caller owns
- **When** PATCH sends a valid cap and confidence 150
- **Then** the answer is 400 and the cap is unchanged

### Requirement: Decision gate chat tool

The system SHALL offer a `decision_gate` tool with `status`, `set` and `clear` for the caller's own projects. Its settings are `priority`, `confidence`, `ask`, `max_questions`, `timeout_minutes`, `plan_revision_approval` and `task_refinement_approval`. A change SHALL keep every other setting.

#### Scenario: Setting confidence

- **Given** a project the caller sees
- **When** the tool sets `confidence` to `40%`
- **Then** 40 is stored and the reply says tasks already waiting stay as they are

#### Scenario: Another person's project

- **Given** a project the caller cannot see
- **When** the tool is asked for its status
- **Then** the reply says the project was not found

### Requirement: Wrong approach revises the plan

The system SHALL answer a WrongApproach escalation by having the planner revise the task's plan: the running Kobold's, else the saved one. Completed steps SHALL be kept and the revised plan saved at once.

#### Scenario: A revision

- **Given** a plan with 2 of 5 steps completed
- **When** the task escalates WrongApproach
- **Then** the 2 steps stay completed and the rest are replaced by new ones

#### Scenario: A step finishes meanwhile

- **Given** a plan being revised
- **When** a step of the live plan is finished before the revision arrives
- **Then** the revision is dropped and the plan stays as it is

### Requirement: Refinement of a task

The system SHALL answer TaskInfeasible, NeedsSplit and MissingDependency escalations by asking Wyvern for a refinement, which may split, add a dependency, revise, remove or change nothing. A change SHALL stop the task's run; unless removed, the task returns to the queue. A split or a revised text SHALL start a fresh plan; an added dependency SHALL keep the plan.

#### Scenario: A revised task

- **Given** a task `[api-2]` that depends on `api-1`
- **When** Wyvern revises its text
- **Then** the task keeps its tag and dependency, carries the new text and is planned afresh

#### Scenario: Nothing to change

- **Given** an escalated task
- **When** Wyvern answers `no_change` with a reason
- **Then** the task goes on as it was and the resolution gives the reason

### Requirement: Split

The system SHALL apply a split by adding 2 to 5 new tasks tagged `<tag>-sN`, each waiting on the one before it. The original task SHALL be narrowed to what remains and wait on all of them. The parts SHALL take the original's priority and dependencies.

#### Scenario: Two parts

- **Given** a High task `[api-2]`
- **When** Wyvern splits it in two
- **Then** High tasks `[api-2-s1]` and `[api-2-s2]` exist, the second waits on the first, and `[api-2]` waits on both

#### Scenario: Splitting a part

- **Given** the task `[api-2-s1]`
- **When** Wyvern would split it again after an escalation
- **Then** a person is asked instead

### Requirement: Missing dependency

The system SHALL make the task wait on an existing task of its area, or on a new one tagged `<tag>-dN`. An existing one SHALL be refused, with nothing changed, when it is not in the area, is the task itself, is already a dependency, or itself waits on the task.

#### Scenario: A cycle

- **Given** `db-1` waits on `api-2`
- **When** Wyvern proposes that `api-2` wait on `db-1`
- **Then** nothing changes and the resolution says `db-1` waits on `api-2` itself

### Requirement: Removal

The system SHALL cancel an escalated task that Wyvern says to remove.

#### Scenario: A task that is not needed

- **Given** an escalated task
- **When** Wyvern answers `remove`
- **Then** the task is cancelled with Wyvern's reason

### Requirement: Refinement of a parked task changes nothing

The system SHALL NOT apply an automatic refinement while the task still waits on a person. When a person answers a refinement escalation with `Handle it automatically`, or its card times out, Wyvern is asked but the task SHALL return to the queue unchanged.

#### Scenario: Handing a split back

- **Given** a NeedsSplit escalation waiting on a person
- **When** they answer `Handle it automatically`
- **Then** no part is added, the resolution says `no change`, and the task returns to the queue

### Requirement: Wrong agent type

The system SHALL hand a WrongAgentType task to an agent type it has not yet run as: the one the Kobold suggested, else Wyvern's choice, else `coding`. The run is stopped, the old conversation deleted, and the new agent starts on a fresh plan.

#### Scenario: A suggestion

- **Given** a `csharp` task
- **When** its Kobold escalates suggesting `python`
- **Then** the task is queued as `python` and `csharp` is recorded as tried

#### Scenario: Nothing left to try

- **Given** no suggestion, no choice from Wyvern, and `coding` already tried
- **When** the task escalates
- **Then** the task fails, listing the types it ran as, and a fix task is asked for

### Requirement: Reassignment limit

The system SHALL send a WrongAgentType escalation to a person once a task has been reassigned 2 times. An answer that is an agent type SHALL run the task as that type; `Handle it automatically` SHALL choose one as before.

#### Scenario: The third time

- **Given** a task reassigned twice
- **When** it escalates WrongAgentType
- **Then** it waits on a card listing the types it ran as

#### Scenario: A named type

- **Given** that card
- **When** the person answers `react`
- **Then** the task is queued as `react`

### Requirement: Failed automatic answers go to a person

The system SHALL send an escalation to a person, with no timeout and the reason on the card, when its automatic answer fails: the planner gives no plan, Wyvern's answer is unusable, or an error occurs.

#### Scenario: An unusable refinement

- **Given** an escalated task
- **When** Wyvern's reply holds no usable JSON
- **Then** the task waits on an escalation card saying the refinement was unusable

#### Scenario: No decision store

- **Given** a server without a decision store
- **When** the planner gives no plan
- **Then** the plan stays as it was and the task goes on

### Requirement: Approval of changes

The system SHALL hold a plan revision (`planRevisionApproval`) or task refinement (`taskRefinementApproval`) that answers an escalation until a person answers a card showing the change. Changes made for a person's own answer, a timeout or an acceptance reopen SHALL NOT wait.

#### Scenario: Approval on

- **Given** `planRevisionApproval` true
- **When** a WrongApproach escalation gets a revised plan
- **Then** the task waits on a card with `Apply`, `Reject` and `Ask for another proposal`, and the old plan stays

#### Scenario: Applying it

- **Given** that card
- **When** the person answers `Apply`
- **Then** the plan is revised and the task returns to the queue

### Requirement: Rejecting a proposal

The system SHALL keep the plan and the task as they were when a person answers `Reject`, with or without words after it, and return the task to the queue. Its next run SHALL hear the answer.

#### Scenario: With a note

- **Given** a proposed plan revision
- **When** the person answers `Reject: keep the REST client`
- **Then** the plan is unchanged and the task's next run is told those words

### Requirement: Asking for another proposal

The system SHALL ask the planner or Wyvern again, with the person's words, when a person answers `Ask for another proposal` or any other free text. The task SHALL stay waiting meanwhile and get a new card. With nothing new proposed, it SHALL resume as it was.

#### Scenario: Free text

- **Given** a proposed refinement
- **When** the person answers `use the proxy instead`
- **Then** Wyvern is asked again with those words and its new proposal comes on a new card

#### Scenario: The same steps again

- **Given** a proposed plan revision
- **When** the planner proposes the same steps again
- **Then** no new card is raised and the task returns to the queue with its plan unchanged

### Requirement: Automatic attempt budget

The system SHALL count automatic plan revisions and refinements with a task's other automatic attempts. At `KoboldLair:Verification:MaxAutomaticAttempts` (default 8, at least 1), the next SHALL NOT be made: before any model is asked, the task waits on a card with no timeout listing what was tried. A change applied from an approval card SHALL count only when it is a refinement.

#### Scenario: The budget is used

- **Given** a task with 8 automatic attempts
- **When** it escalates WrongApproach
- **Then** no planner is asked and the task waits on a card opening `Automatic attempts used up:`

#### Scenario: No decision store

- **Given** the same task on a server without a decision store
- **When** it escalates
- **Then** the task fails with a permanent error

### Requirement: Answering the budget card

The system SHALL fail the task permanently when a person answers its attempt-budget card with `Handle it automatically`. Any other answer SHALL clear its automatic attempts, retries and acceptance attempts and return it to the queue.

#### Scenario: Instructions

- **Given** a task waiting on its budget card
- **When** the person writes `use SQLite for the tests`
- **Then** the counts are zero and the task is queued

#### Scenario: Giving up

- **Given** the same card
- **When** the person answers `Handle it automatically`
- **Then** the task is Failed and its error starts `automatic attempts used up`

### Requirement: The task hears the resolution

The system SHALL store a note on the task's plan when an escalation revises the plan, refines the task or reassigns it, unless `KoboldLair:Planning:ResolutionFeedback` is false (default true). It opens with `[Escalation resolved — <id>]`, says what changed, and either what not to retry or, on a reassignment, where the earlier agent got stuck.

#### Scenario: After a revision

- **Given** a plan revised with 2 steps kept and 15 remaining
- **When** the note is written
- **Then** it names the kept steps, lists the first 12 remaining and says 3 more, and names the blocker not to retry

#### Scenario: After a reassignment

- **Given** a `csharp` task handed to `python` with one step finished
- **When** the note is written
- **Then** it names the earlier type, the finished step, the files that step was to write, and the blocker
