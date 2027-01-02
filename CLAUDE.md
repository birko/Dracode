# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build and Run Commands

```bash
# Build entire solution
dotnet build ./DraCode.slnx

# Run with .NET Aspire (recommended - starts all services with dashboard)
dotnet run --project DraCode.AppHost

# Run individual services
dotnet run --project DraCode.KoboldLair.Server  # KoboldLair backend
dotnet run --project DraCode.KoboldLair.Client  # KoboldLair web UI

# CLI agent with task
dotnet run --project DraCode -- --provider=openai --task="Your task here"

# (the exit code is 1 when a task was not completed)

# Build TypeScript (DraCode.KoboldLair.Client)
cd DraCode.KoboldLair.Client && npm run build
```

## Project Structure

9 projects in the solution (`DraCode.slnx`):

| Project | Purpose |
|---------|---------|
| `DraCode` | CLI console application (Spectre.Console) |
| `DraCode.Birko` | Birko.Framework aggregator — pulls in the core agent library (Birko.AI agents, LLM providers, tools) for the solution |
| `DraCode.AppHost` | .NET Aspire orchestration (service discovery, telemetry) |
| `DraCode.ServiceDefaults` | Shared Aspire configuration (health checks, resilience) |
| `DraCode.KoboldLair` | Multi-agent system core library (agents, models, services, orchestrators) |
| `DraCode.KoboldLair.Server` | WebSocket server hosting for KoboldLair (references `DraCode.KoboldLair`) |
| `DraCode.KoboldLair.Discovery` | Finding, starting and connecting to the local daemon; `daemon.json`'s format (no other dependencies, AOT-compatible) |
| `DraCode.KoboldLair.Client` | Multi-agent system web UI (TypeScript / Shadow DOM components) |
| `DraCode.KoboldLair.Tests` | Test suite for the KoboldLair system |

## Architecture

### KoboldLair Multi-Agent Hierarchy

```
Dragon (Interactive)     ← User's only touchpoint - requirements gathering
    ↓ Creates specification
Wyrm (Automatic)         ← Pre-analyzes specs, creates recommendations (WyrmProcessingService, 60s)
    ↓ Creates wyrm-recommendation.json
Wyvern (Automatic)       ← Analyzes specs, creates task breakdown (WyvernProcessingService, 60s)
    ↓ Creates task files + analysis.json (guided by Wyrm recommendations)
Drake (Automatic)        ← Supervises task execution (DrakeExecutionService, 30s)
    ↓ Creates Drakes, summons Kobolds
Kobold Planner (Automatic) ← Creates implementation plans with atomic steps
    ↓ Plans ready for execution
Kobold (Automatic)       ← Executes plans step-by-step (per-project parallel limits)
```

- **Dragon**: Interactive chat for requirements → creates project folder and `specification.md`
  - Dragon Council: SageAgent (specs/features/delete), SeekerAgent (import), SentinelAgent (git status/diff/commit/merge), WardenAgent (the work going on: task details/progress/workspace/retry/
    execution/decisions/notifications/verification), KeeperAgent (the setup: agent limits/providers/external paths/costs/
    lifecycle layer/decision gate/preview/reset/delete). Split by TASK-307: Warden held 33 tools; no tool is in both,
    `CouncilSplitTests` pins it
  - **Whose projects** (TASK-360): the council looks projects up only through its session's `CallerProjects`
    (`DragonService.ProjectsOf`): the caller's own, every one for an admin. Another owner's project, by name or id, is
    answered like one that does not exist. Give a new council tool `CallerProjects`, never `ProjectService`, and add it to
    `CouncilAccessTests`. A name matches whole (id, name, folder name), never in part (TASK-347: `shop-admin` was answered
    with `shop`). A new or imported project whose name another owner uses is refused as taken. `view_cost_report` counts
    the caller's projects; the budgets and rate limits are an admin's. Sentinel works in an imported project's own
    repository, and an unknown name creates nothing
  - **What a caller may change** (TASK-361): every council tool runs behind `GuardedTool`, which asks
    `CouncilPermissions.NeededFor(tool, action)` on each call: what `TurnReceipt` classes as a change takes the permission
    its REST counterpart takes (`manage_projects` unless listed there), reading takes none. `DragonSession.Permissions`
    are the token's. `answer_decision` takes `execute_agents`, and a `reload` naming a provider `manage_config`
- **Wyrm (Pre-Analysis)**: Reads specs, provides recommendations → creates `wyrm-recommendation.json` with languages, agent types, tech stack, complexity
  - WyrmRecommendation also includes `Constraints` (explicit spec restrictions) and `OutOfScope` (features explicitly excluded from scope)
  - **Lasting project records** (TASK-215, FEATURE-078 D7; only with the lifecycle layer, TASK-211): Wyrm is given the
    project's records (`ProjectConventions.PromptSection`) and returns `Records` (conventions, vocabulary terms,
    hard-to-reverse choices, each quoting its specification line) and `RetiredRecords` (id + reason).
    `ProjectConventions.Merge` keeps a record by id or by kind and text, adds new ones (`CONV-n`, `TERM-n`, `DEC-n`), retires
    one only with a reason and never deletes; a record left out stays, and one whose quote is not in the specification is
    dropped. Saved as `project-conventions.json` (what the conventions checker, TASK-219, reads) with `conventions.md`
    rendered from it; kept out of `wyrm-recommendation.json`, and kept by a project reset
  - **WyrmProcessingService** (60s): Monitors New projects, runs Wyrm pre-analysis, transitions to WyrmAssigned.
    An unusable pre-analysis (`WyrmPreAnalysisAgent.RecommendAsync`: an empty reply, JSON still broken after one repair
    with the parser's error, no `AnalysisSummary`, a failed model call) leaves the project New with the reason in its
    error message, retried next cycle; no default recommendation stands in for it (TASK-299). After
    `MaxUnusablePreAnalyses` (3) in a row the project goes to Failed with the reason, for `retry_analysis`; a failed or
    unconfigured model call (`ModelCallFailedException`, with its `LlmFailure`) is no unusable reply and neither counts
    nor clears the count, which lives in the service's memory (TASK-319). A project with its Wyrm switched off goes to
    WyrmAssigned with no pre-analysis, and its analysis finishes like any other; agents switched off stay off across a
    restart; the project's own Wyrm provider and model win over the global ones (TASK-377)
- **Wyvern**: Reads specs + Wyrm recommendations, breaks into tasks → creates `{area}-tasks.md` files, persists `analysis.json`
  - WyvernAnalysis includes `Constraints`, `OutOfScope`, and `RequirementsCoverage` (maps spec requirements to task IDs)
  - **Decision ledger** (TASK-214, FEATURE-078 D6; lifecycle layer on): each feature keeps `Feature.Decisions`
    (`FeatureLedger`: D1…, proposed / approved / deferred / changed / removed, the person's reason, Dragon's
    recommendation, an append-only history), saved in the features sidecar. Dragon has Sage record each choice of the
    interview with `manage_feature add_decision` (recommendation required) and only the person's verdict with `decide`
    (reason required). Wyvern's prompt (`Wyvern.FeaturesSection`) builds only approved and changed decisions and names the
    rest as not to build; a feature with nothing decided to build stays Ready. A Ready feature with a proposed
    decision holds the analysis and re-analysis (`ProjectService.FeaturesAwaitDecisionsAsync`). Rendered as
    `docs/features/FEATURE-NNN-*/decisions.md` by the lifecycle layer, carried by `GET /projects/{id}/features`
    (`decisions`) and shown in the Spec tab
  - **Requirements traceability**: Every spec requirement must map to at least one task
  - **Rich task descriptions**: Task descriptions must include acceptance criteria, target files, and public API signatures
  - **Task granularity guidelines**: Avoids shared dump files, splits large integration tasks
  - **Every task of an analysis has an id of its own** (TASK-387, `WyvernAnalysisParts.SettleIds`): settled over the whole reply
    before anything reads it. An id another task has (in the reply or already written) is renamed, dependencies and coverage
    following; a task already written (same id and name, or a Done one's name) takes that task's id, so what waits for it waits
    for the right one. `TotalTasks` is counted, never the model's. A reply of only questions that fail `ask_human`'s checks is
    analysed again without questions
  - **A re-analysis may add nothing** (TASK-354): with tasks planned and no feature waiting for its tasks, a reply (or an
    outline) naming no areas is accepted: the planned tasks stay in `analysis.json`, the task files are not rewritten and
    the project goes on. A first analysis, a waiting feature or a reply without an `areas` list still fails. A project
    whose tasks were all done already finishes without a Drake (`DrakeExecutionService`)
  - **Web file rules only for a web stack** (TASK-305, `WebStack`): "JavaScript → js/", "CSS → css/" and the rest
    (`WebStack.FileRules`) reach Wyvern's analysis only when Wyrm's recommendation names a web language, stack or agent
    type (`WebStack.Names`), and the planner's and the Kobold's default rules only for a web agent type
    (`WebStack.IsWebAgentType`), as is the Kobold's execution rule on `.js` / `.ts` import extensions (TASK-330,
    `KoboldPromptBuilder.AppendExecutionRules`); Wyvern's `structure` example uses placeholder keys. Before, every project got them, and an
    analysis of a .NET project could copy the example's `js/` and `css/`
  - **WyvernProcessingService** (60s): Monitors WyrmAssigned projects, runs detailed analysis, transitions to Analyzed
  - **Overseer** (TASK-204, FEATURE-078 D25): `WyvernAgent` works from the project folder with read-only tools only
    (`list_files`, `read_file`, `search_code`, and `project_decisions` when `WyvernFactory.ProjectDecisions` is set), and
    its analysis may take up to `OverseerTurns` (8) turns before its JSON. `ConsultAsync` asks it something outside an
    analysis, over the same turns: a task refinement and an agent-type choice go through it (TASK-264; one turn ended on a
    lookup and read as "no JSON"), and an unusable answer is logged with its first 400 characters (`Wyvern.Start`).
    An analysis reply that is not valid JSON is asked to be repaired once with the parser's error
    (`WyvernAgent.RepairJsonAsync`, TASK-265: a quoted phrase of the specification copied unescaped failed whole
    analyses); a repair still broken fails the analysis as before. A reply cut at the model's output limit (`max_tokens`)
    is not invalid JSON but unfinished: it fails as `AnalysisCutException` and is never sent for repair, nor is a cut
    repair accepted (TASK-309). The whole breakdown is one reply: on the configured glm-5.3 (131,072 output tokens) that
    fits about 260 tasks, on vLLM, SGLang or llama.cpp (8,192) about 15. A cut breakdown is made in parts (TASK-329,
    `Wyvern.AnalyzeInPartsAsync`): an outline (structure, constraints, out of scope, the areas with their scope, the
    specification's requirements, any questions), one reply per area given the tasks written before it, merged by
    `WyvernAnalysisParts` (an id another area used is renamed, the part's own dependencies following), and one more reply
    for requirements no task covers; each part is repaired once like the one reply. The Wyvern then keeps
    `AnalyzesInParts`, so the project's later analyses start in parts. An area still cut on its own is written in batches
    (TASK-331, `Wyvern.AnalyzeAreaInBatchesAsync`): at most `AreaBatchSize` (8) of its tasks a reply, each batch given
    every task written so far and saying in `more` whether the area has tasks left; a cut batch is asked again at half
    the size, and one cut at 2 fails the analysis as cut. A batch writing only tasks already written ends the area, as do
    `MaxAreaBatches` (25). The reply for uncovered requirements is not batched
  - **Questions** (TASK-170, FEATURE-078 D26): an analysis that may ask (a decision store exists and `IAskHumanPolicy`
    allows it) can return up to three `questions` (the `ask_human` shape) and no tasks. `DrakeFactory.AskProjectQuestionsAsync`
    stores them as decisions on the whole project (empty `TaskId`, `AskHuman`, no timeout) and raises their cards; the
    service skips the project while one is open (`ProjectService.AnalysisWaitsOnPersonAsync`, read from the store, so a
    restart changes nothing). An answer goes through `DrakeFactory`'s store fallback (no Drake holds the task-less
    decision); the next analysis gets the answers in its prompt and may not ask again. One round per analysis, counted
    from `AnalyzedAt`, so a changed specification asks afresh
  - **Question chain** (TASK-201, FEATURE-078 D18, D24, D27): `QuestionChain` (`DrakeFactory.Chain`) takes a question
    up the levels above its asker (`QuestionLevel`: Worker, Supervisor (Drake), Overseer (Wyvern), Dragon, Person;
    stored numbers). Only up, each level once; the first `IQuestionLevel` that answers stops it, and a question no
    level answers reaches the person as a decision whose `Path` (`PathJson` column) records the levels it climbed.
    `DrakeFactory.ResolvePendingDecisionAsync` sends the answer back down that path (`OnAnsweredAsync`). No level is
    registered yet, so every question still reaches the person; the analyzer's questions go through it (from the
    Overseer), and an answer given on the way is stored answered with no card. Every project, no switch. A Kobold's
    `ask_human` climbs it from the Worker (TASK-202, `Drake.QuestionChain`): one no level answers parks the task as
    before; one a level answers is stored answered and returned to the Kobold at once (`AskHumanOutcome.Answer`), with no
    park and no card. The per-task question cap counts both. **Drake answers** at the Supervisor level (TASK-203,
    `SupervisorLevel`): only from `Drake.SupervisorSourcesAsync` (the task's title plus its full description and the
    constraints read from the project's `analysis.json` / `wyrm-recommendation.json`, its saved plan, and earlier answers
    for it and the tasks it depends on). A repeated question is answered from the record without a model; otherwise a
    tool-less `QuotedAnswerAgent` (the Kobold planner's model, tracked as `drake-supervisor`) must quote the settling
    line, and its answer is dropped unless the quote is in the sources and the answer is acceptable for the question
    (`QuotedAnswerLevel`, shared with Wyvern's and Dragon's levels). A level that looked and found nothing returns
    `LevelAnswer.Declined`; one that could not check (a failed model call, an unusable reply, a quote with under 3 letters or
    digits or not in the sources) returns null, and Dragon then neither says the specification is silent nor records the
    person's answer as its definition (TASK-392). Wyvern's and Dragon's levels also read the features'
    decision ledgers (TASK-239, `FeatureLedger.SourceText`: each decision with what its state means for building). **Wyvern answers** at the Overseer level (TASK-205,
    `OverseerLevel`) from the project's `specification.md`, its `analysis.md` and the project's answered decisions, with
    Wyvern's model (`wyvern-answer`). **Dragon answers** at its level (TASK-206, `DragonLevel`) only from
    the specification's text and the project's answered decisions, with Dragon's model (`dragon-answer`); a question
    neither settles reaches the person with "The specification does not cover this, so your answer defines it." added
    to its context (`IQuestionLevel.NoteForPerson`, `ChainOutcome.PersonNote`). The person's answer to such a question
    comes back down to Dragon's level, which writes it into the specification (TASK-207,
    `SpecificationService.AppendDefinitionAsync`: "- question — answer" under "## Definitions", saved as a new version;
    no re-analysis is triggered, running Kobolds see the version change). **Agent answers are the person's to review**
    (TASK-208, D21): a decision an agent answered stores `AnsweredBy`, `AnswerReason` (its quote) and `AgentAnswer`, and
    is offered as a `decision_required` card (`AwaitsReview`; metadata `answeredBy`, "Keep the agent's answer" first,
    then the question's options) on every connect and in Needs you (`agent_answer`) until the person keeps or overturns
    it with `answer_decision` (`DecisionDesk` → `DrakeFactory.ReviewAgentAnswerAsync`). It never holds the task. An
    overturn stores the person's answer as the resolution (the agent's kept) and sends it down the path; on a task, the
    task reopens (a running one keeps running) and its plan is revised through the WrongApproach route
    (`Drake.ApplyOverturnAsync`; with no Drake holding it, the task is reopened in its file and its Drake revises before
    the next run, `RevisedAt`), and the Kobold hears that a person overturned the agent's answer; on the project,
    `ProjectService.ReanalyzeAfterOverturnAsync` re-runs the analysis only while every task is Unassigned, else it is
    recorded and the reply says how many tasks had started. An unreviewed agent answer is not passed to dependent tasks
    as a person's words. **Recommended answers and rounds** (TASK-209, D22): every question carries a recommended answer the question
    accepts and a one-line reason (`AskHumanQuestion.Recommended`/`RecommendationReason`; `ask_human`'s required
    `recommended`/`recommended_because`, Wyvern's `recommended`/`recommendedBecause`; `AskHumanTool.Problem` refuses one
    without); an agent's answer offered for review recommends Keep for its quote. The card carries `recommended` and
    `recommendedBecause` (`PendingDecisionNotification.Recommendation`); the web dock shows it with Accept even on a
    closed card, at most five cards at once (`ROUND_SIZE`) with "N more waiting", and "Accept all recommended" for the
    round. `DecisionDesk.AcceptRecommendedAsync` (Warden's `accept_recommended`) answers one or every open decision with
    its recommendation; escalations, approvals and questions asked before this carry none
- **Drake**: Monitors tasks, summons Kobolds → updates task status, manages git worktrees for feature branches
  - **DrakeExecutionService** (30s): Picks up analyzed projects, creates Drakes, summons Kobolds. A cycle starts each
    project's work and does not wait for it (TASK-290: one cycle awaited every run of every project); a project still
    working from an earlier cycle is skipped, so nothing within a project overlaps itself, and `StopAsync` waits for
    every project's runs to save and end before the flush (TASK-121). Within a project each area's work (its
    Drake's reload, orphan recovery and runs, whole) goes on by itself (TASK-321): a ready task in one area no longer waits
    for another area's run, a Drake at work is never removed, the project's completion waits for its areas
    (checked before a cycle starts their work, never after, TASK-373), and
    `MaxConcurrentProjects` bounds the areas at work at once. Wyrm's, Wyvern's (analyses and re-analyses)
    and the verification cycles do the same (TASK-322): each project's work goes through `ProjectWork`, held by
    `PeriodicBackgroundService`, whose `StopAsync` waits for it; each service keeps its `MaxConcurrentProjects`. An area whose
    unassigned tasks are none of them ready unloads its Drake only when nothing in it needs one
    (`MayUnloadIdleDrake`: no failed, blocked, parked, running or orphaned task, the rule its creation follows; a task
    blocked by another area's failure is unblocked only by its Drake, TASK-373); failure
    recovery and decision expiry work only through live Drakes (TASK-287: such an area's failed task was never retried).
    The project's Drake limit (`MaxParallelDrakes`, or its `drake.maxParallel`) bounds the Drakes **doing work**, not the
    Drakes that exist (TASK-316): every area that is not complete and not fully blocked gets its Drake, and a Drake
    starts ready tasks only holding a work slot (`DrakeFactory.TryHoldWorkSlot`), freed when it has nothing running and
    nothing ready, or is removed. An area only waiting (a failed task awaiting retry, a parked one) holds no slot, so it
    no longer keeps another area's ready work from starting
  - **DrakeMonitoringService** (60s): Monitors stuck Kobolds, handles timeouts. The Kobold factory is the server's,
    shared by every Drake; a Drake sweeps, counts and unsummons only the Kobolds of its own tasks (`Drake.OwnKobolds`,
    TASK-289: one project's short timeout failed another project's runs), and cancels a stuck run before failing it
  - **ReasoningMonitorService** (45s): Detects stuck loops, stalled progress, repeated errors, budget exhaustion → creates escalation alerts.
    The same kind again on a task that already had one (`RepeatedKind`) also files a fix task (`monitor-stuck-loop`,
    `monitor-stalled`, `monitor-repeated-blocker`, `monitor-budget`; TASK-223)
  - **Escalation routing** (`HandleEscalationAsync`, `EscalationRouter`'s since TASK-339): Routes Kobold escalations to upstream agents:
    - **A running task waits for its answer** (TASK-269): an escalation (any kind, no disposition) on a task with a run
      holds it (`EscalationRouter.Hold.cs`; the Kobold's own escalation holds it before the handler starts): `IsTaskParked` is
      true, so the run stops at its next turn boundary with its conversation saved, and the picker, monitors and orphan
      recovery leave it. The escalation is settled once the run ended (`RunStopWait`, 5 min, then cancelled), on the
      saved plan; the task then goes back to Unassigned and resumes its checkpoint, unless the answer parked it. A
      planner giving no plan (`RevisePlanAsync` returns null), an unusable refinement answer or an error goes to a
      person on the escalation card, saying why. A second escalation while one holds the task is dropped. (A run that
      went on had every revision dropped by TASK-267's guard, which stays for unheld runs.)
    - `WrongApproach` → KoboldPlannerAgent.RevisePlanAsync (preserves completed steps, revises remaining): a live
      Kobold's plan, else the task's saved plan (a parked task, orphan recovery, a run already ended; TASK-173). The task
      is told what changed (TASK-026, `Planning:ResolutionFeedback`, on by default): `EscalationResolutionNote` (tagged
      `[Escalation resolved — <id>]`: the steps kept, the steps now, the latest blocker not to retry) is stored on the plan
      (`ResolutionNotes`) and handed to a live Kobold (`Kobold.PlanRevised`), which hears it before its next model call,
      its step tracking following the revised plan; a later run hears it in its first prompt, or once on resume
    - `TaskInfeasible` / `NeedsSplit` / `MissingDependency` → Wyvern proposes (TASK-257, `Wyvern.RefineTaskAsync`, given
      the task's text and the area's tasks; `WyvernRefinementResult.Parse`), Drake applies (`EscalationRouter.Refinement.cs`).
      - **split:** the task is narrowed to what is left and waits on new `[tag-sN]` parts, which run in order;
      - **add_dependency:** an existing tag of the area (refused when unknown, the task itself, already there, or a
        cycle) or a new `[tag-dN]` task;
      - **revise:** the text is rewritten, keeping its tag and dependencies;
      - **remove:** `CancelTaskAsync`.
      A parked task is refined too when its own decision is answered "Handle it automatically" or times out (TASK-353). While
      a decision is being applied the reconcile leaves its task alone (`DecisionParking.Settle`), so nothing applies it twice.

      A change stops the task's run at once, and the run's end writes nothing over it (`_settledKobolds`, shared with
      the cancel). The task goes back to Unassigned on a fresh plan (split, revise) or its own plan (a dependency), and
      hears TASK-026's note (`ForRefinement`), which a replaced plan hands to the next. No change, or an answer that
      cannot be applied, changes nothing, and the resolution says why
    - `WrongAgentType` → another agent type takes the task (TASK-258, `EscalationRouter.Reassignment.cs`): the Kobold's
      `reflect` `suggested_agent_type` (Birko's `EscalationAlert.SuggestedAgentType`), else `Wyvern.ChooseAgentTypeAsync`,
      else `coding`, never one in `TaskRecord.TriedAgentTypes`. The run is stopped, the plan replaced and the checkpoint
      deleted, and the new agent is briefed (`EscalationResolutionNote.ForReassignment`: the earlier type, its finished
      steps and their files, its blocker). After `MaxReassignments` (2), the next goes to a person, whose answer naming
      an agent type runs the task as that type ("Handle it automatically" picks one); with no type left it fails
  - **The lifecycle layer at the repository root** (TASK-213, FEATURE-078 D4; layer on): `ProjectLayer` keeps it as the
    lifecycle skills do, at `ProjectService.ResolveProjectFolder` (the project folder for a new project, `SourcePath` for
    an imported one). `README.md`, `AGENTS.md` and `CHANGELOG.md` are seeded once when missing and then belong to the
    project; only `AGENTS.md`'s `<!-- koboldlair:conventions -->` block is re-rendered from Wyrm's records (a guide
    without the markers is left alone). `docs/features/` is rendered from the specification's features (one
    `FEATURE-NNN-<name>/idea.md` each and an index; numbers in the `.koboldlair` marker), unless the repository has a
    features folder of its own. An imported repository is never given a local path. `ProjectService.RefreshLifecycleLayerAsync`
    runs on creation (Dragon, REST), when the layer is switched on, after each plan rendering (`DrakeFactory.AfterPlanRendered`)
    and after Wyrm's records; it commits exactly the files it wrote (`ProjectGit.CommitFilesAsync`, "docs: the lifecycle
    layer, by KoboldLair") when `Project.LifecycleCommits` is on: on for a project KoboldLair creates, off for an imported
    one, switched with `PATCH /lifecycle { commit }`, Keeper's `lifecycle_layer commits_on|commits_off` and the Settings tab
  - **Rendered plan** (TASK-212, FEATURE-078 D2, D3, D31; lifecycle layer on): `ProjectPlanRenderer` writes the project's
    plan in the standard layout in its `tasks/` folder, beside the per-area lists Drake works from: `EPIC-001-<name>/`,
    one `STORY-NNN-<name>/` per specification feature ("Other work" for tasks with none), a `TASK-NNN-<title>.md` per task
    (lifecycle state, blocked flag, priority, dependencies as TASK numbers, tag, area, the context and acceptance criteria
    of the task's description in `analysis.json`, and the human test plan Wyvern wrote for it, `humanTestPlan`, TASK-238),
    and a `README.md` dashboard. Numbers and
    file names are fixed the first time and kept in `.plan-ids.json`. One-way: every file says not to edit it, a file
    left in the rendered folders is removed, and every task scan reads only top-level `*-tasks.md`. Rendered by
    `DrakeFactory.RenderPlanAsync` after each Drake save (`Drake.OnTasksSaved`), after a change made without a Drake
    (retry, cancel, priority, an overturn), and when the layer is switched on
  - **Task states** (TASK-210, FEATURE-078 D1): every view names a task in the lifecycle vocabulary
    (`TaskLifecycle.State`): to do (Unassigned, BlockedByFailure), in progress (NotInitialized, Working,
    AwaitingHumanDecision), verify (`Verify`, 7), done, failed (kept beside them), cancelled (`Cancelled`, 8). Blocked is
    a flag with its reason (`TaskLifecycle.BlockedReason`): a failed dependency, a question waiting on the person, or a
    cancelled dependency. A task parked on a review or approval card is in `Verify` (`TaskLifecycle.ParkedStatus`); both
    parked states count as parked (`TaskLifecycle.IsParked`), and reconciling with the stored decisions moves a review
    parked before this to `Verify`. A cancelled task is never picked up, counts as finished for its area and project, and
    the tasks waiting on it wait, flagged; cancel through `Drake.CancelTaskAsync` / `DrakeFactory.CancelTaskAsync` (Warden's
    `cancel_task`, `POST /api/v1/tasks/{id}/cancel { reason }`, the Board's Cancel), refused for a done, cancelled or
    parked task; a running task's run is stopped, and its end writes nothing over the cancel (TASK-257). A
    task cancelled, refined or reassigned while its finished work is checked stays so (`TaskCompletionPipeline.WasTaken`, asked again
    after the checks; write a run's end through `UnlessTakenAsync`, TASK-394). A cancelled
    task is never parked, and overturning an agent's answer on one only records the answer (TASK-393). The task views
    carry `state` and `blocked`; the task file's status cell reads "🟡 in progress · working"
    (the stored word last, which the reader takes); the Board's columns are To do, In progress, Verify, Done and
    Failed · Cancelled
  - **The decision table** (TASK-167): `pending_decisions` has indexes on its four lookups; a decision over 256 KB
    (question, escalation, proposal) is refused (`DecisionTooLargeException`), and the caller falls back as with no store.
    Resolved decisions are kept for the project's life (Kobolds hear past answers, dependent tasks inherit them) and go
    when the project is deleted.
  - **Parked tasks** (TASK-019, FEATURE-027): `Drake.ParkTaskAsync` moves a task to `AwaitingHumanDecision` (`Verify` for an `Approval`) on a
    `PendingDecision` stored in the `pending_decisions` table (a host built without the store refuses parking and the
    caller keeps the automatic path). The stored decision is the source of truth: Drake reconciles its tasks to it on
    every reload. A parked task is skipped by the work picker, its Kobold cannot overwrite it, and the monitors leave it
    alone; its area keeps a Drake. A decision's timeout is optional: `DrakeMonitoringService` expires overdue ones
    through the automatic escalation path, and one with no timeout waits until answered. Parking, the reconcile, expiry,
    a person's answer, `ask_human`, an overturn and the answers a task hears are `DecisionParking`'s (TASK-338); the
    `Drake` methods named here delegate to it
  - **Escalation to a person** (TASK-020): `HandleEscalationAsync(alert, disposition?)` asks an
    `IEscalationDispositionPolicy` (`DrakeFactory.DispositionPolicy`, set at startup to the decision gate below) and
    parks the task when it answers `HumanDecisionRequired`.
  - **Decision gate** (TASK-023, FEATURE-029): `DecisionGate` (`Services/DecisionGate.cs`) is both Drake hooks
    (`DispositionPolicy`, `AskHumanPolicy`). At each escalation and question it reads the project's
    `DecisionGatePolicy` (`Project.DecisionGate`, `DecisionGateJson` column) over the server default
    (`KoboldLair:DecisionGate`), knob by knob: an unset knob inherits, and unset everywhere is the behaviour before
    (everything automatic, questions unlimited, nothing times out).
    - **Knobs:**
      - `PersonDecidesFromPriority`: escalations on tasks at this priority or above go to the person; `Off` turns a
        server default off.
      - `PersonDecidesBelowConfidence`: so does an escalation whose latest reflection is below this; 0 is off.
      - Either suffices, for every escalation kind.
      - `AllowAskHuman` and `MaxQuestionsPerTask` (0 is no cap) limit questions.
      - `DecisionTimeoutMinutes` (0 waits): a parked escalation then takes its automatic route, a question is answered
        "timed out", and a proposed change is applied. Acceptance approval and review cards never time out.
      - `PlanRevisionApproval`, `TaskRefinementApproval` (off by default): see "Approving a change" below.
    - **Where it changes:** `GET`/`PATCH /api/v1/projects/{id}/decision-gate` (owner-scoped; PATCH: a knob absent
      stays, `null` inherits again, a value sets it; GET carries the overrides, the server default and the policy in
      force), Keeper's `decision_gate` (status / set / clear), and the Settings tab's "When you decide"
      (`kobold-decision-gate-panel`).
      A change starts from `DecisionGatePolicy.Copy()`, never a copy listing the knobs by hand (TASK-356: a PATCH of one
      knob cleared the two approvals).
    - A change applies to the next escalation; waiting tasks stay as they are.
    - **Approving a change** (TASK-255):
      - with `PlanRevisionApproval` / `TaskRefinementApproval` on, a plan revision or task refinement answering an
        escalation parks the task on a `Proposal` card (`ChangeProposal` in `ProposalJson`, `EscalationRouter.Proposals.cs`)
        showing the change;
      - **Apply** applies it; **Reject** keeps the old plan or task, and the Kobold hears the person's words;
        **Ask for another proposal** (or free text) asks the planner or Wyvern again with those words, on a new card
        (the task stays parked meanwhile: `Drake._reproposing`, which the reconcile honours; an unchanged plan is no
        new proposal; TASK-260);
      - the gate's timeout applies it;
      - a change made for an explicit disposition (the acceptance reopen, an overturn, "Handle it automatically", a
        timeout) never waits. A parked task absorbs further
    escalations unless a disposition is passed explicitly. Parking cancels the task's current run (each run in
    `ExecuteTaskAsync` registers its own cancellation) and keeps its worktree. An answer goes through
    `Drake.ResolvePendingDecisionAsync` / `DrakeFactory.ResolvePendingDecisionAsync`: "Handle it automatically" runs the
    escalation's automatic route, any other answer is recorded for the agent and the task resumes from its plan.
  - **ask_human** (TASK-021, FEATURE-028): Kobolds on a plan run get an `ask_human` tool (never Wyvern or Wyrm). The
    question (`AskHumanQuestion`: text, options, free-text flag, context) is stored as JSON on a `PendingDecision` with
    `Source = AskHuman`, and `Drake.AskHumanAsync` parks the task, refused when `IAskHumanPolicy`
    (`DrakeFactory.AskHumanPolicy`, default unrestricted) disallows it or the task's question cap is reached. Unlike an
    escalation, the run stops itself at its next turn boundary rather than at once, so on a plan run the
    question and its result end the saved conversation. An answer to a question with options must name one of them unless free text is allowed: its text in any case, the
    start of its text ending at a word, or its number (TASK-176, D9), stored as the option's full text; one naming two is
    refused as ambiguous, with the options numbered;
    `ResolvePendingDecisionAsync` returns a `DecisionAnswerResult` (`InvalidAnswer` leaves the question open).
    A question wins over the run's end (TASK-171, D11): asked in the turn that finishes the plan or on the last
    iteration, the run still stops as parked (Kobold Working, plan not Completed, conversation saved), and a finished
    plan resumes past its last step rather than from step 1. In parallel mode (D10) every batch Kobold stops at its turn
    boundary once the task is parked (`Kobold.IsTaskParked`), no further group starts, a batch's plan copy
    (`BatchSteps`) saves by merging its own steps, log entries, reflections and escalations into the stored plan, and
    only the asking batch keeps the checkpoint, resumed only by a batch with the same steps. The stored plan is marked
    Completed once every step succeeded (no single copy sees that), and a parallel run whose plan completed finishes its
    task as orphan recovery does (`CompleteOrphanedTaskAsync`; TASK-303).
  - **Answers on resume** (TASK-022): Drake hands each summoned Kobold its task's answered and timed-out decisions
    (`Kobold.HumanAnswers`, oldest first). The Kobold hears each as a user message written as from a person and opening
    with `[Human answer — decision <id>]`, never as a tool result. A run resumed from its checkpoint gets only answers
    whose tag its restored conversation lacks (no "delivered" marker is stored), and a run with an answer waiting
    resumes its checkpoint even on the plan's first step. A fresh prompt lists every answer. A
    timeout is said as "no answer, timed out", with what the automatic route did (stored on the decision's escalation).
    When the decision store cannot be read, `SummonKoboldAsync` summons nothing and the task waits for a later cycle,
    rather than run without its answers. A task also hears what a person wrote for every task it depends on, directly
    or through others and in any area (TASK-175, FEATURE-028 D8): answers, typed escalation instructions, approval
    remarks and rejection reasons, never timeouts or "handle it automatically", each named as the other task's under
    its decision's tag. Such an inherited answer never makes a first-step run resume a checkpoint.
  - **Decision cards:** a park raises a `decision_required` project notification and an answer or timeout a
    `decision_resolved` one; the metadata keys and the response schema are `PendingDecisionNotification`'s, the
    contract the Dragon and web clients render and answer (TASK-024, TASK-160). `DecisionDesk` is the person's side
    (TASK-024): on `client_ready` the `/dragon` socket sends one `decision_required` card per open decision of the
    caller's projects, read from the decision store (not the notification list), so a card returns on every connect
    until answered or timed out. A new card, or its `decision_resolved`, goes to every session whose user can see the
    project. The client answers with `{ type: "answer_decision", decisionId, answer }`, handled off the session's loop so a
    slow answer never holds up its other messages (TASK-262), and gets
    `decision_answer_result` (`Resolved`, `AlreadyResolved`, `InvalidAnswer` or `NotFound`, with a message); a decision
    outside the caller's projects reads as `NotFound`. Warden's `pending_decisions` tool lists and answers them from
    the chat. The web dock (TASK-160) sends `client_ready` after each `project_selected` and resumed session; a
    `client_ready` after the welcome only asks for the cards and never reaches Dragon. `DecisionNotifications`
    (Server) raises and retires the cards' notifications: an answered decision's `decision_resolved` is kept read (the
    person did it), a timed-out one unread.
  - **Task state is Drake's** (TASK-153): a Drake's `TaskTracker` and the area's task file are what Drake works from;
    the task store (`ITaskRepository`) holds a copy the tracker writes to, in the order the changes were made, each with
    the record as it was then, a failed write logged with the task id (TASK-293). A save's WAL checkpoint clears only the
    entries before the mark it took with its snapshot (`TaskStateWal.MarkAsync`; a logged change and its tracker update
    are one step against it, `TaskStateStore`'s gate), so an entry logged while the save was writing is kept. Change a task through its Drake, or its file
    when no Drake holds it — `DrakeFactory.RetryFailedTaskAsync` does this for a retry and
    `DrakeFactory.SetTaskPriorityAsync` for a priority change (TASK-154), each for REST and Warden's tool. A change
    made only in the store is overwritten by the next save, or lost on a restart.
    A Drake's reload (`ReloadTasksFromFileAsync`, every cycle) writes a save still in its 2 s debounce first and then
    updates its tracked records in place (`TaskTracker.ReloadFromFileAsync`), so a handler holding a task across a model
    call changes the tracked task; an unreadable file leaves them as they were. A removed Drake is flushed and closed
    (`DrakeFactory.RemoveDrakeAsync`; a project reset closes them without writing) and writes its file no more. One
    completion sync runs at a time per task, and the monitor leaves a live run's finish to that run (TASK-292).
    **Two classes of their own** (TASK-310): `TaskStateStore` holds the tracker, the WAL, the debounced save, the
    reload and the WAL replay after a crash; `TaskCompletionPipeline` takes a finished run to Done (the sync, Wyrm's
    verification steps, the acceptance check, the handoff note, the commit, the save), for a live run and orphan
    recovery alike. Drake delegates to both; the other seams are TASK-337 – TASK-341. **The acceptance gate** (TASK-337):
    `AcceptanceGate` holds the acceptance check and its checkers, the reopen and its escalation, the review card's
    answer, and the fix tasks with their rounds and ranking (`FixImpact`); the pipeline calls it, and Drake keeps
    one-line wrappers (`FileFixTaskAsync`, `ReopenFixedTasksAsync`). **Decision parking** (TASK-338): `DecisionParking`
    holds parking a task on a decision, reconciling with the store, expiry, resolving an answer, `ask_human`, an
    overturn, the answers a task hears and the decision cards' callbacks; Drake keeps its public methods as wrappers.
    **Escalation routing** (TASK-339): `EscalationRouter` holds the route of an escalation (the drop of one on a finished
    task, the hold, the person route, the attempt budget, revision, refinement, reassignment and proposals); the partial
    files `Drake.Hold.cs`, `.Refinement.cs`, `.Reassignment.cs`, `.Proposals.cs` and `.Attempts.cs` became its parts
    (`EscalationRouter.*.cs`). Drake keeps `HandleEscalationAsync` and the settings (`RunStopWait`, `ProposalPolicy`).
    **Ready tasks** (TASK-340): `ReadyTaskScheduler` (not `TaskScheduler`, .NET's name) holds which tasks are ready
    (`GetUnassignedTasks`, `HasReadyTasks`), their dependencies met across the project's areas, a task blocked by a
    failed dependency and unblocked again, and the order ready tasks start in; Drake keeps them as wrappers. Its
    cross-area loads are static (`OtherAreaTaskTexts`, `TasksOfOtherAreas`), and `DrakeExecutionService`'s check for a
    fully blocked area reads through them and its dependency parser rather than a copy of its own, so an unreadable
    area's file no longer hides the done tasks of the areas read after it. **Worktrees** (TASK-341): `WorktreeManager`
    holds where the project's repository lives (`GetProjectFolder`: an imported project's source, else the folder above
    its tasks), the worktree of a task's feature branch (`SetupFeatureBranchWorktreeAsync`), how many runs use each (one count for all Drakes, since a feature's tasks may be in
    several areas; whatever works in a worktree takes it with `AcquireFeatureWorktreeAsync`, one step with setting it up, TASK-395) and
    whether a run's end removes it (`AcquireWorktree`, `ReleaseWorktreeAsync`, TASK-168's rules); the completion pipeline
    uses it, and Drake keeps wrappers
  - **Git Worktrees**: Creates isolated worktrees per feature branch for parallel-safe execution
  - **Post-task verification**: After task completion, runs Critical-priority verification steps (e.g., `tsc --noEmit`) from Wyrm recommendations,
    before the acceptance check and before Done is written: a failed step reopens the task with the step's output as
    its finding, through the acceptance check's route and attempt count (escalated or failed past
    `MaxAcceptanceReopens`), whether or not that check is on (TASK-285; it used to log and leave the task Done). A step naming a file not
    written yet (a later task's) is skipped as not yet applicable, never a failure (TASK-277,
    `Drake.VerificationStepApplies`: tokens with an extension, not options, URLs, globs, redirect targets or `-c` code;
    a command with `cd` is not checked). The steps run where the Kobold worked, in a feature worktree its code folder
    (TASK-357: they ran in the worktree's root, where a build found no project)
  - **Acceptance check** (TASK-025, FEATURE-031; runs when `KoboldLair:Verification:TaskAcceptanceEnabled` is on, or for
    a project with the lifecycle layer switched on whatever that setting, TASK-237; `Drake.Acceptance`; run by
    `AcceptanceGate`, TASK-337): before
    a finished task's Done reaches the WAL, `TaskAcceptanceService` holds it to what its own description promises —
    each target file exists and is not empty, each name in its `Exports:` clause is declared in those files. A broken
    promise reopens the task (`AcceptanceAttempts`, plan revised through the WrongApproach route, finished steps kept)
    up to `MaxAcceptanceReopens` (2); the next failure escalates to a person (TASK-222, FEATURE-078 D9, D29): the work
    is committed and the task waits on an `Approval` card carrying an escalation (`AcceptanceReview.IsEscalation`), which
    lists each attempt's findings and never times out. "Approve" marks it Done, a note sends it back once more (a
    person's rejection always reopens, past the limit too, and its next failure escalates again), and "Handle it
    automatically" fails it with a permanent error and a fix task naming what is unmet (also what happens with no
    decision store): a fix task of kind `acceptance` (TASK-231, below under Fix tasks; Critical for a missing export,
    else High), and when it is done the task reruns with its attempts cleared. The check reads the task's full
    description (TASK-268: `TaskRecord.Description`, Wyvern's text kept beside the title line, `FullText`; a task from
    before reads it from `analysis.json` by its id, `Drake.EnsureDescription`; a rewritten task has none), as do the
    Kobold, its planner and the checkers. Its prose criteria ("Must implement:", "Acceptance criteria:";
    `AcceptanceResult.Criteria`), and an exports clause no text match settles (prose, a name declared elsewhere, no file
    to look in), are settled by the intent check when it runs to its end (`ITaskChecker.SettlesCriteria`, FEATURE-031 D6
    changed: no separate judge). A task's target files are those its title names (`TargetText`; the description's first
    sentence only when the title names none: a description names other tasks' files and data files as context), a bare
    name of a path already named is that file, and an empty `__init__.py` is no empty target. What is left (those criteria where no settling checker ran, a clause
    that will not parse, a name found only in another file) parks the task on an `Approval` decision after committing
    its work: an answer starting "Approve" marks it Done (any
    remark kept on the decision), anything else rejects it with that text as the unmet criterion. A review card never
    times out, and the feature is not offered for merging while a task waits. Orphan recovery finishes a task whose plan
    completed the way a run's end does (TASK-286): the verification steps, this check, Done through the WAL, the handoff
    note and the commit, in its feature worktree; it used to set Done directly and leave its work uncommitted.
    **Checkers** (TASK-217, FEATURE-078 D8, D10, D30): after its own checks, and only when those found no broken
    promise, the check runs `Drake.TaskChecks` (`DrakeFactory.TaskChecks`, a `TaskCheckRunner` over `ITaskChecker`s)
    on every task, cheapest `Cost` first, every checker every time (TASK-266: stopping at the first with findings
    surfaced the next checker's only on the next round). Findings share one shape
    (`TaskFinding`: checker, kind, text, evidence) and reopen the task like an unmet promise (same `AcceptanceAttempts`
    and cap), all of them at once; the reopen note also asks to keep comments and docs consistent with what the fix changes
    or removes. An **advisory** checker's findings (`ITaskChecker.Advisory`; the comment checker only, FEATURE-078 D32)
    never reopen, never use an attempt and never reach a person: a task with only advisory findings is Done and they go
    to one Low-priority fix task of kind `advisory` (any fix task's own are only logged, TASK-404); beside blocking findings they ride
    in the reopen note as optional; on a review card they show as "Noted, not blocking". An advisory fix task quotes the
    task it tidies after `TaskAcceptanceService.TidiedTaskMarker` and is held only to that task's files (paths its findings
    quote, a data file say, are no promise) and skips the checkers; a checker that throws goes to the review card as "could not run", never a pass. A checker is usually a
    `CheckerAgent`: a tool-less agent supplying its role, process, rules and the material it reads, answering
    `{ "findings": [...] }` (a reply without that list throws). Registered in `Program.cs`: the **intent checker**
    (TASK-218, `IntentChecker`, cost 10, the Kobold model tracked as `intent-check`): did the task build what its
    description asked — `missing`, `wrong` or `extra`, each quoting the requirement — read from the description, the
    answers given for the task (`TaskCheckInput.Answers`) and the files it touched (its target paths, its plan's files,
    what `git status` shows changed in the workspace; never outside it, capped at 12k chars a file and 48k in all;
    `TaskMaterial`, shared by the checkers), then the **correctness checker** (TASK-221, `CorrectnessChecker`, cost 20,
    `correctness-check`): likely bugs in the change, each with file and line, the input or state and what goes wrong,
    read from git's diff of the task's edits (`TaskMaterial.DiffAsync`, 24k chars) and the touched files; style,
    performance, missing tests and missing features are not its findings; then the **comment checker** (TASK-220,
    `CommentChecker`, cost 30, `comment-check`): comments the change wrote that contradict the code (`stale`) or carry
    what already lives elsewhere — the code beside them, the task or specification, git history (`redundant`, naming
    where) — never for length, and not a "why" comment, API documentation or a licence header; read from the same change
    material (`TaskMaterial.ChangeAsync`). The intent checker leaves comments to it. Between correctness and comments, the
    **conventions checker** (TASK-219, `ConventionsChecker`, cost 25, `conventions-check`): code the change wrote that
    breaks one of the project's recorded conventions (`convention`) or goes against a recorded hard-to-reverse choice
    (`decision`), each finding starting with the record's id; read from the active `CONV-n` / `DEC-n` records in the
    project folder's `project-conventions.json` (TASK-215; vocabulary and retired records are not rules), only those still
    in force (`ProjectConventions.InForce`: the quoted source is still in the specification, TASK-240), and the change
    material. A project with nothing in force passes without a model call. A changed specification of a layer-on project
    goes back through Wyrm before its re-analysis (`ProjectService.RouteChangedSpecificationThroughWyrm`), which retires
    and adds records; the REST update marks a specification modified as Dragon's does
  - **Lifecycle layer switch** (TASK-211, FEATURE-078 D5): `Project.LifecycleEnabled` (a `projects` column, added off to an
    older table). Off, a project behaves as before FEATURE-078: no checker agents (`TaskChecks` skipped), the last
    acceptance failure fails with a fix task instead of a person's card, and failures and monitor alerts file no fix task
    (`Drake.FileFixTaskAsync` returns null except for kind `acceptance`), and no plan is rendered. With it on, the acceptance check and its checkers run
    whatever the global setting (TASK-237, FEATURE-078 D8); off, the global setting decides as before; the question chain (D27) and bug fixes apply everywhere. Each Drake asks the project live
    (`Drake.LifecycleEnabled`, set by `DrakeFactory`; unset means on). A project Dragon creates is on or off by the
    person's answer: Dragon asks before Sage creates the specification, `manage_specification` create refuses without
    `lifecycle_layer`, and the answer travels in the features sidecar (`lifecycleLayer`,
    `SpecificationService.ReadLifecycleChoiceAsync`) to `ProjectService.RegisterProject(..., lifecycleEnabled)`. A project
    made through REST is on unless `lifecycleEnabled: false`; an imported one, and one created before the switch, is off.
    Switched by Keeper's `lifecycle_layer` (status/on/off), `PATCH /api/v1/projects/{id}/lifecycle { enabled }`
    (`ManageProjects`, owner-scoped; the project views carry `lifecycleEnabled`) and the workspace's Settings tab (not on a
    phone)
  - **Constraints propagation**: Collects constraints from both Wyrm and Wyvern, displays prominently to Kobolds as "⛔ PROJECT CONSTRAINTS" block.
    Each Drake gets its project's Wyvern when `DrakeFactory` creates it (`WyvernForProject`, set by `ProjectService`,
    which never changes the project's status; a new Wyvern reloads `analysis.json`), and loads `wyrm-recommendation.json`
    then (TASK-225: before, nothing called `SetWyvern`, and every reader of the Wyvern through Drake saw none)
- **Kobold Planner**: Creates structured implementation plans → enables resumability
  - **Where plans live** (TASK-267): every Drake uses the server's one `KoboldPlanService` (`DrakeFactory.PlanService`,
    with its `SqlPlanRepository`; each Drake used to build its own, file-only). A load returns a plan still waiting in its
    save queue; an immediate save replaces a queued older copy; a flush retires its queue (a dead queue had swallowed
    every later save); the queue writes the latest plan, not the first queued. A reopen's revision is saved at once, and
    a run never resumes past its plan's end while a step is open (a reopened task's next run had loaded the finished
    plan, "resumed from step 9/8" and done nothing); resumed after a revision, it is told so, not "the server restarted".
    The reasoning monitor counts "no step progress" from no earlier than the run's start (`LastProgress`), and a revision
    is dropped when a step finished while it was planned
  - **Written whole** (TASK-314): the plan files, `plan-index.json`, the conversation checkpoints and
    `planning-context.json` are written through a temp file swapped in (`AtomicText`, Birko's `AtomicFile`, shared with
    the task files). An unreadable index is rebuilt from the `*-plan.json` files, never read as empty (the next save
    writes it back); an unreadable `planning-context.json` is kept as `planning-context.json.unreadable` and started
    afresh
  - **Conversation checkpoints** (TASK-133): each task's conversation is saved beside its plan
    (`kobold-plans/{plan}-context.json`, `TaskConversationCheckpoint`) in Birko's checkpoint format
    (`ConversationCheckpoint.Serialize`). It is trimmed to 50 messages by Birko's `ConversationTrimmer`, which keeps the
    first user message and never splits a tool call from its result. A resumed run gets back its text, tool calls and
    results. A file saved before TASK-133 is converted on load. Which checkpoint a run resumes, what it is told on
    resuming, what a stopped run saves and when a checkpoint that broke its resume is dropped are `PlanResume`'s (TASK-333)
  - **Module API signatures**: Receives extracted export statements from existing workspace files for cross-module awareness.
    What the planner is given about the workspace (its files, module APIs merged with other branches', files in use,
    related plans, insights, best practices) is gathered by `PlanningContextGatherer` (TASK-334). A file is module
    source by its path inside the workspace (`IsModuleSource`, TASK-336): not in an ignored folder or a test folder,
    not a test file by its language's naming; it used to match "test", "bin" and "obj" anywhere in the full path, so a
    workspace under `contest-app` or `latest` got no module APIs
  - **Reads before it plans** (TASK-308): it holds `list_files`, `read_file` and `search_code` beside its plan tool (nothing
    that writes or runs) and `PlannerTurns` (8) turns, and is told to read a file before planning a change to it. Drake's
    one planner is shared by its tasks, so each plan runs on `InWorkspace(dir, paths)`, a copy reading the task's own
    workspace: the Kobold's (its feature worktree), and for a revision `Drake.PlannerForAsync` (a live Kobold's, else the
    feature worktree's, else the project's, with the granted paths)
  - **No plan is a failure** (TASK-284): `CreatePlanAsync` throws `PlanningFailedException` on a failed or unconfigured
    model call (with the provider's `LlmFailure`), and on an answer without a plan after one reminder
    (`NoPlanReminder`); there is no one-step "Execute task" stand-in. Drake fails the task with "Planning failed: …" and
    that classification (`Kobold.FailPlanning`), so recovery retries a transient cause, and the task does not run; any
    other exception while planning still runs the task without a plan
  - **Plan revision**: `RevisePlanAsync` revises plans after escalation, preserving completed steps and generating new remaining steps.
    The planner is told of the steps skipped only because one they depend on failed, and every step is renumbered 1..n, the
    kept ones too. `KoboldImplementationPlan.RevisedAt` marks it (`StepsRenumbered`): judge stalls and repeated blockers on
    `ReflectionsSinceRevision()`, never on all reflections, since an older one names another step by the same number (TASK-389)
  - **Coherence check** (TASK-028, `Planning:CoherenceCheck`, off by default): after a step fails for good, is skipped,
    or completes with output a later step uses (`PlanCoherence.ToCheck`), `update_plan_step` asks one tool-less call on
    the planner's model (`PlanCoherenceCheck`, tracked as `plan-coherence` under the task's id) which later steps no longer hold. Those are
    rewritten in place (`PlanCoherence.Apply`; steps auto-skipped after a failure may run again) and named in the reply;
    a step it revised before is never revised again, and that, or more than half of the remaining steps, escalates
    WrongApproach (`Plan coherence: …`). A healthy step nothing depends on costs no call
- **The Kobold limit** (TASK-378): `KoboldFactory.TryReservePlace` takes a project's place at the check and gives it back
  once the Kobold is assigned (`KoboldPlace.Fill`), so tasks starting together never pass the limit; create a project's
  Kobold only through it (`Drake.SummonKoboldAsync`). A parallel plan's batches wait for a place instead of leaving their
  steps out. A person's reassignment (`batch_task_operations`) stops the task's run first (`Drake.ReassignTaskAsync`)
- **Kobold**: Executes plans step-by-step → outputs to `workspace/` subfolder
  - **How a run ends** (TASK-282, `RunOutcomePolicy`): one decision for all three run paths, from Birko's
    `AgentRunOutcome` and the plan, never from words in the reply. A failed LLM call or unconfigured provider fails the
    run (its plan is kept, TASK-391); with a plan, a `Failed` step or one skipped because a step it depends on failed (`PlanCoherence.BlockedPrefix`)
    fails it (the plan is marked failed, so the next run plans afresh), an open step leaves it Working to resume, and
    only then is it Done; without a plan, only `Completed` with a tool call or a non-empty reply is Done, and running out
    of iterations, a cut reply, a missing tool call or another stop fails it
  - **A cut reply goes on** (TASK-295, `Kobold.ContinuePastTruncationAsync`): a reply cut off at the output limit (its
    tool call never runs) is continued on every run path with `TruncationNotice` (write a large file with `write_file`
    then `append_to_file`), the cut turn's tool calls dropped (`WithoutCutToolCalls`; Claude's non-streaming parse keeps
    one). A second cut with no plan step finished since raises NeedsSplit (recorded on the plan, saved first; with no plan the cut run fails) and the run
    ends as it is
  - **A malformed tool call is answered, not fatal** (TASK-294, Birko TASK-1107): a call whose arguments are not valid
    JSON is never run; the model hears the parser's error and the text it sent as that call's result, the reply's other
    calls run and the run goes on, on every provider. `MalformedToolCallTests` pins it through a Kobold
  - **A step's files are its evidence** (TASK-283, `StepFileEvidence`): a step naming files is auto-advanced (the model
    did not mark it) only when the validators pass and each file was written during the step (its `StartedAt`, less
    `ClockSlack`; a step never started has no evidence) and is not empty; `update_plan_step completed` is refused while
    a named file is missing or empty, naming it. A reopened task's existing files no longer complete its steps
  - **The first prompt has a budget** (TASK-296, `FirstPromptBudget`): a specification context over 40,000 characters has its
    specification text cut at a line end (what Drake put around it stays: constraints, analysis, structure, the
    external-location note), closing with the sections left out and the specification's fingerprint (so TASK-320's
    resume check still knows a cut copy; its note is cut the same way); the workspace list never enters `.git`,
    `node_modules`, `bin`, `obj` or `.vs` at any depth and names at most 300 files, then how many more. Each tool
    result is capped by Birko (TASK-1100, 30,000 characters)
  - **The conversation has a budget** (TASK-327, Birko TASK-1105): `KoboldFactory` sets each Kobold's
    `MaxConversationCharacters` from its model's context window (`ConversationBudget`: tokens less a quarter, at most
    16,384, for the prompt, tools and reply, times 3): the stored model's (`provider_models.ContextWindow`, read into
    `ProviderConfig.ContextWindows`, which `appsettings` may also set), else the provider's `contextWindow` setting, else
    `Limits:DefaultContextWindowTokens` (131,072; 0 sends everything). Over it, each call sends Birko's copy: the first
    user message, a note of what was left out, and a tail that never splits a tool call from its result; the run and its
    checkpoint keep everything. A provider's context-length refusal (`ContextWindowExceeded`) is permanent, never retried
    as it is, and the task's error says so (`RunOutcomePolicy.ContextWindowExceededNote`)
  - **Self-reflection**: `reflect` tool called every 3 iterations to report progress, confidence, blockers, and decision (continue/pivot/escalate); a blocker written as "None", "n/a", "no blockers" or "None — …" is stored as none, and
    the monitor, notes and cards read an older one so (`ReflectionBlockers`, TASK-261)
  - **Escalation triggers**: Low confidence (<30%), stalled progress (3+ flat reflections), or explicit `escalate` decision
  - **No console tools** (TASK-300): a Kobold holds neither `ask_user` nor `display_text` (no person reads a server run's
    console; `ask_user` always answered with an error). A project with external paths tells its Kobolds to confirm a new
    location outside them with `ask_human` on plan runs, and not to create one without (`Kobold.ExternalLocationNote`;
    a run that does not hold `ask_human`, such as a task whose planning gave no plan, is told the second, TASK-332,
    `Kobold.SpecificationForPrompt`);
    `KoboldToolNamesTests` fails when a Kobold's prompt names a tool its run is not offered
  - **Mandatory execution rules**: Read-before-write, no duplicate declarations, import consistency
  - **Integration task protocol**: Tasks with 4+ dependencies force reading all dependency files before writing
  - **One plan section** (TASK-306): a run of the whole plan and a parallel batch get the same "Working the Plan"
    protocol (`KoboldPromptBuilder.PlanProtocol`) through one builder (`AppendPlan`); each instruction is said once, the
    tools keep their own argument lists, and no "ERROR ANALYSIS" block is asked for (nothing read it). `KoboldPromptTests`
    pins it
  - **Moving through the plan** (TASK-391): the plan moves on with `KoboldImplementationPlan.MoveToNextOpenStep` (the next
    open step, else an earlier open one, else a failed one, else past the end), never with Birko's `AdvanceToNextStep`,
    which landed on steps finished out of order and restarted them. A run that failed only on its model call keeps its
    plan `InProgress`, so the retry goes on after the finished steps; the plan is marked failed when a step did not succeed
    (`RunOutcomePolicy.FromPlan`) or the run threw. A task with no plan goes through `StartWorkingWithPlanAsync` too, with
    the run's cancellation and the person's answers (`StartWorkingAsync` is gone). A parallel run also takes up a step an
    earlier batch left in progress
  - **A parallel batch's own steps** (TASK-402): a batch starts on, moves among and updates only its own steps
    (`KoboldImplementationPlan.IsOwnStep`, `FirstOwnStep`), and its run stops once they are done; its siblings' read as open
    in its copy. No group starts while a step of the one before is open: the run ends and the task is taken up again
  - **One plan run** (TASK-311): `Kobold.StartWorkingWithPlanAsync` works a plan with step detection, conversation
    checkpoints and resume; a task with no plan (planning off or gave nothing, an ad-hoc `/kobold` run) runs without one
    (`RunWithoutPlanAsync`). The basic plan path, which saved only the plan and detected no steps, was deleted, and
    `Planning:UseEnhancedExecution` with it: false is warned about at startup and ignored. The first prompt is
    `KoboldPromptBuilder`'s (the text out of `Kobold.cs`), and how a run ends is `RunOutcomePolicy`'s
  - **Constraints display**: Project constraints shown prominently to prevent spec violations
  - **Handoff notes** (TASK-274, `Planning:HandoffNotes`, on by default): one Kobold per task stays. When a task is
    Done, before its commit (so the diff is its own), one tool-less call on the planner's model (`HandoffNoteWriter`,
    tracked as `handoff-note` under the task's id; a task going to a person's review or escalation card has it written before
    its commit too, as an approval finds no diff, TASK-404) writes `TaskRecord.HandoffNote` in four sections: `## Interface`
    (routes with request and response shapes, exported names, formats), `## Choices`, `## Unfinished or fragile` and
    `## Do not redo` (`HandoffNote.Parse`, 4,000 characters). A failure leaves no note; the task stays Done.
    - **Who reads it.** A task's dependency context (`BuildDependencyContextAsync`) carries each Done dependency's note.
      The dependencies of those dependencies give only their interface section (`HandoffNote.Interface`), once each.
      The whole context is capped at 12,000 characters.
    - **Other areas.** Dependencies are looked up in the task's own area and then in the project's other areas, so a
      frontend task waiting on a backend one hears about it.
    - **Where it shows.** It is stored with the task (tracker JSON, `tasks` table) and shown in `view_task_details`
      and the REST task view (`handoffNote`).

**Choosing an agent type** (TASK-328): `AgentTypeGuide.Text()` gives what each registered type is for (`AgentTypeGuide.Descriptions`) and the selection rules in order (technology named, file extension, goal, quality work, the main technology of several, `coding` last). It goes in the user message of the three places that choose one: Wyvern's analysis (every task's `agentType`), `Wyvern.ChooseAgentTypeAsync` (with the tried types left out) and Wyrm's pre-analysis (`RecommendedAgentTypes`). It came from the Wyrm task delegator (`WyrmAgent`, `WyrmRunner`, `select_agent`), retired with `/wyvern`'s `submit_task`, `get_tasks`, `get_task` and `get_markdown`, which no client sent since 7cb5e3c.

### Agent Types (21 total)

**Base Classes**:
- `Agent` - Abstract base for all agents
- `OrchestratorAgent` - Base for orchestrators (Dragon, Wyrm, Wyvern) with helper methods:
  - `GetOrchestratorGuidance()` - Common orchestration best practices
  - `GetDepthGuidance()` - Model-specific reasoning instructions
  - `ExtractTextFromContent()` - Robust content parsing
  - `ExtractJson()` - JSON extraction from markdown
- `CodingAgent` - Base for coding-related agents
- `MediaAgent` - Base for media-related agents

**Coding Agents** (located in `DraCode.Agent/Agents/Coding/`):
- `coding` - General coding tasks
- `debug` - Debugging and troubleshooting
- `documentation` - Technical documentation
- `refactor` - Code refactoring
- `test` - Testing and test automation

**Specialized Coding Agents** (located in `DraCode.Agent/Agents/Coding/Specialized/`):
- `csharp`, `cpp`, `assembler` - Systems languages
- `javascript`, `typescript`, `css`, `html` - Web fundamentals
- `react`, `angular` - Web frameworks
- `php`, `python` - Scripting languages

**Media Agents** (located in `DraCode.Agent/Agents/Media/`):
- `media` - General media tasks
- `image` - Image processing (extends MediaAgent)
- `svg` - Vector graphics (extends ImageAgent)
- `bitmap` - Raster images (extends ImageAgent)

**Specialized Agents**:
- `diagramming` - UML, ERD, flowcharts

### LLM Providers (10)

Located in `DraCode.Agent/LLMs/Providers/`:
- `OpenAiProvider` - OpenAI GPT models ✨ **Streaming**
- `ClaudeProvider` - Anthropic Claude models ✨ **Streaming**
- `GeminiProvider` - Google Gemini models ✨ **Streaming**
- `AzureOpenAiProvider` - Azure OpenAI Service ✨ **Streaming**
- `OllamaProvider` - Local Ollama server ✨ **Streaming**
- `LlamaCppProvider` - Local llama.cpp server (extends OpenAiCompatibleProviderBase) ✨ **Streaming**
- `GithubCopilotProvider` - GitHub Copilot API ✨ **Streaming**
- `ZAiProvider` - Z.AI (Zhipu) GLM models (glm-4.5, glm-4.6, glm-4.7) ✨ **Streaming** 🔧 **Coding Endpoint**
- `VllmProvider` - vLLM local inference (extends OpenAiCompatibleProviderBase) ✨ **Streaming**
- `SglangProvider` - SGLang inference (extends OpenAiCompatibleProviderBase) ✨ **Streaming**

**All providers support streaming responses** for real-time token-by-token display.

**Z.AI Coding Endpoint**: When using Z.AI with coding agents (csharp, python, javascript, etc.), the provider automatically routes requests to the specialized coding endpoint (`https://api.z.ai/api/coding/paas/v4/chat/completions`) for optimized code generation.

### Built-in Tools (11)

Birko.AI's default set (`Agent.CreateTools`, `C:\Source\Birko\Framework\Birko.AI\Tools`):
- `list_files` - Directory listing
- `read_file` - File reading, in pages of whole lines (`offset`, `limit`) for a long file (Birko TASK-1100)
- `write_file` - File writing (an existing file is refused unless `check_exists=false`; a missing `content` is an
  error and writes nothing, `""` writes an empty file: Birko TASK-1100, pinned through a Kobold by TASK-318)
- `edit_file` - Replace text in a file; a miss answers with the closest lines (Birko TASK-1103)
- `append_to_file` - Add to the end of a file
- `delete_file`, `move_file` - Delete or move a file or directory, under the workspace path checks (Birko TASK-1101)
- `search_code` - Code search with regex
- `run_command` - One program (`command`, `arguments`) or a whole line through the shell (`command_line`, Birko
  TASK-1102), in the project's command sandbox for a Kobold (TASK-245)
- `ask_user` - User interaction
- `display_text` - Output display

A Kobold holds all but `ask_user` and `display_text` (TASK-300); `KoboldFileToolsTests` pins the file tools, the shell
line under the sandbox, and `update_plan_step` / `reflect` leaving their arguments to their schemas (TASK-312).

### Dragon Tools (22)

Located in `DraCode.KoboldLair/Agents/Tools/`:
- `list_projects` - List all registered projects
- `manage_specification` - Create, update, load specifications
- `manage_features` - Manage features within specifications
- `delete_feature` - Delete Draft features from specifications (NEW - 2026-03-14)
- `view_specification_history` - View specification version history
- `approve_specification` - Approve projects for processing
- `add_existing_project` - Register existing projects
- `git_status`, `git_diff`, `git_commit`, `git_merge` - Birko.VersionControl.Git's tools (TASK-132), given Sentinel's
  project lookup; a merge through `git_merge` records the feature in the CHANGELOG (TASK-216) through its after-merge
  hook
- `manage_external_paths` - Add/remove allowed external paths
- `retry_analysis` - Retry failed Wyvern analysis (list/retry/status actions)
- `agent_status` - View running agents (Drakes, Kobolds) per project
- `retry_failed_task` - Retry failed tasks by resetting to Unassigned
- `set_task_priority` - Manually override task priority (critical/high/normal/low) to control execution order
- `view_task_details` - View detailed task info, errors, plan step progress (NEW - 2026-03-14)
- `project_progress` - View project progress analytics, completion %, breakdowns (NEW - 2026-03-14)
- `view_workspace` - Browse generated output files in workspace (NEW - 2026-03-14)
- `delete_project` - Permanently remove cancelled projects from registry (NEW - 2026-03-14)
- `pause_project` - Temporarily pause project execution (short-term hold)
- `resume_project` - Resume paused or suspended project
- `suspend_project` - Long-term hold for projects awaiting external changes
- `cancel_project` - Permanently cancel project (terminal state, requires confirmation)
- `view_cost_report` - View LLM usage costs, budgets, and rate limit status (NEW - 2026-03-19)
- `pending_decisions` - List and answer the decisions agents wait on, for the user's projects (Warden, TASK-024)
- `batch_task_operations` - Batch task ops: list/reset blocked tasks, reassign agent type (NEW - 2026-03-19)

A tool that reads a project's tasks uses `ProjectTasks.Areas` (TASK-398): each area from its live Drake, else from its task
file, an unreadable one named; never "the files when there is no Drake", which left finished and fully blocked areas out. A
tool that takes a task finds it with `ProjectTasks.Find`: its id, the first 8 characters or its tag, and a reference to several
tasks is refused with their full ids. Read a tool's arguments with `ToolArguments`: a model's arrive as JSON values, not strings.

### Kobold Planner Tools (1 + 3 read-only)

Located in `DraCode.KoboldLair/Agents/Tools/`:
- `create_implementation_plan` - Creates structured plans with atomic steps
- `list_files`, `read_file`, `search_code` - Birko's, read only, in the task's workspace (TASK-308)

### Kobold Execution Tools (4)

Located in `DraCode.KoboldLair/Agents/Tools/`:
- `update_plan_step` - Mark plan steps as completed/failed/skipped (injected during execution)
- `reflect` - Self-assessment tool called every 3 iterations: reports progress, confidence, blockers, and decision (continue/pivot/escalate). Triggers escalation alerts on low confidence or stalled progress (NEW - 2026-03-15)
- `modify_plan` - Suggest plan modifications during execution (if enabled). It keeps the plan on the step being worked, changes
  no finished step, and in a parallel batch only the batch's own, moving and adding none (TASK-398)
- `ask_human` - Ask a person a question on a plan run; parks the task until answered (TASK-021). Kobold only

`update_plan_step`'s `step_index` and `reflect`'s `progress_percent` / `confidence_percent` take `3`, `3.0` or `"3"`
(`ToolArguments.ReadWholeNumber`, TASK-301); anything else, or a missing one, is refused naming the argument. `reflect`
used to read an unreadable value as 0, a confidence under the escalation threshold.

### Shared Planning Context Service (NEW - 2026-02-09)

Located in `DraCode.KoboldLair/Services/`:
- `SharedPlanningContextService` - Comprehensive cross-agent coordination and learning system
  - **Multi-Agent Coordination**: Tracks active agents, detects file conflicts, finds related plans
  - **Drake Supervisor Support**: Agent lifecycle management, activity monitoring, project statistics
  - **Cross-Project Learning**: Records task metrics, analyzes patterns, provides insights
  - **Thread-Safe Design**: Concurrent dictionaries, file locking, LRU cache (max 50 projects)
  - **Persistence**: Auto-saves to `planning-context.json` per project on agent completion + shutdown
  - **Key Methods**:
    - `RegisterAgent` / `UnregisterAgentAsync` (a run's outcome) / `ReleaseAgent` (a run ended without one: cancelled,
      parked, stopped, unfinished) - Lifecycle management. An agent is at work until its run ends; nothing expires it, so
      whoever takes a Kobold away releases it (`Drake.UnsummonKobold` does; TASK-390)
    - `GetFilesInUseAsync(projectId, askingTaskId)` - The files of the other tasks' plans in progress, never the asking
      task's own
    - `GetRelatedPlansAsync` - Find plans touching similar files
    - `GetSimilarTaskInsightsAsync` - Learn from past executions (duration, steps, iterations)
    - `GetProjectStatisticsAsync` - Aggregate metrics (success rate, avg duration, active agents)
    - `GetCrossProjectInsightsAsync` - Learn from other projects
    - `GetBestPracticesAsync` - Extract patterns by agent type
  - **Documentation**: `docs/SharedPlanningContextService.md`

## Following the lifecycle skills (TASK-224, FEATURE-078 D28)

`.github/lifecycle-skills.json` lists each skill folder of birko/project-lifecycle-skills that KoboldLair mirrors, its
counterpart(s) here and the skills commit it was last reviewed at. `.github/workflows/lifecycle-skills.yml` runs weekly
(and by hand) and keeps one issue, labelled `lifecycle-skills`, listing the commits since each review; it closes the issue
when nothing is unreviewed. After reviewing a change: `python .github/scripts/lifecycle_skills.py reviewed <skill|all>`,
and commit the mapping. A new mirrored skill or counterpart is added to the mapping.

## Key Technical Details

- **The CLI** (TASK-400): `DraCode/Program.cs` only reads the settings file and the terminal; the run is `CliApp` and
  `CliSettings` (console, environment and agent passed in), compiled into the tests (`CliAppTests`). A task is done only on
  `AgentRunOutcome.Completed`; without a terminal nothing is asked; provider settings expand `${NAME}`; an unknown
  provider stops the run. Escape every text put in Spectre markup, `[` included
- **.NET 10.0**, C# 14.0, nullable reference types enabled
- **TypeScript 5.7** for DraCode.KoboldLair.Client (ES2020 modules, Shadow DOM components)
- Configuration in `appsettings.json` / `appsettings.Development.json`
- Providers disabled by default in base config, enabled per-environment
- **LLM Retry Logic**: All providers use exponential backoff with `SendWithRetryAsync`
  - Handles 429 (rate limiting), 5xx errors, timeouts, network failures
  - Respects `Retry-After` header; configurable via `RetryPolicy`
- **Failure Recovery System** (added 2026-02-09)
  - Automatic retry of failed tasks with transient errors
  - Exponential backoff: 1min, 2min, 5min, 15min, 30min (max 5 retries), counted from each failure by `TaskTracker.SetError`
    (`RetryBackoff`, TASK-352; the job used to set it as the retry began, and lost it at once). `StartRetry` keeps the
    previous error in the task's message
  - Circuit breaker pattern: 3 failures = 10 minute pause
  - Error classification (TASK-129): a failed model call is judged by its provider's classification (Birko's
    `LlmFailure`), carried from `Kobold.Failure` through Drake and the WAL to `TaskTracker.SetError`, which stores
    `ErrorCategory` and retries no sooner than Retry-After (the later of it and the backoff). Text alone (tool output,
    exceptions, timeouts) goes through `ErrorClassifier`, which reads network, timeout, auth, config and syntax words,
    but no longer HTTP codes, rate limits or quotas; unrecognised text is transient. The recovery job reads the stored
    category. A failed commit is a permanent error, written through the WAL (TASK-286).
    A run that changed nothing fails, unless the task's work is already committed, by an earlier run or its finished fix task
    (TASK-394); a landed commit clears `CommitFailed`. A landed commit is recorded in
    the WAL too, so a replay after a crash before the save keeps the task Done with its commit; a project with no
    repository keeps a replayed Done, and only a git project's Done with no commit is demoted for a rerun
  - Background service runs every 5 minutes (`FailureRecoveryJob`, on Birko's `AddBackgroundJobs` /
    `AddRecurringJob<T>` since TASK-136; each run resolves the job from its own DI scope)
  - **Fix tasks** (TASK-223, FEATURE-078 D14): when recovery gives up on a task — a permanent error, or its retries used
    up (`FailureRecoveryJob.GaveUpReason`; not an acceptance failure, which files its own fix of kind `acceptance`,
    nor a fix task) — its Drake
    files one fix task (`Drake.FileFixTaskAsync`, `AcceptanceGate`'s, kind `failure`): `TaskRecord.FixesTaskId` / `FixKind` link it, it takes
    the failed task's priority, and its text never carries the failed task's `[token]` or dependency clause, so it never
    reads as that task. One per task and kind stands until done (a failed fix still stands). Within a priority, fix tasks
    are picked first, the one most tasks wait on (directly or through others, in the Drake's area) first. When a fix is
    Done, the failed task goes back to Unassigned with its retries and acceptance attempts cleared, and a task blocked
    only by failed dependencies waits as usual again
  - **A task's tag** (TASK-231): a dependency `api-1` names the task whose text *starts* with `[api-1]`
    (`TaskTags.Of` / `TaskTags.Is`, used by every dependency check). A tag quoted later in a task's text — a fix task
    or reopen note naming another task, an "[intent]" finding — never makes it that task
- **Streaming Support**: All 10 providers support real-time token streaming (added 2026-02-06)
  - Enabled by default for Dragon interactive chat
  - Automatic fallback to synchronous mode on streaming failures
  - WebSocket message type: `dragon_stream` with real-time chunk delivery
  - Client displays streaming text with animated cursor
- **Task Prioritization System** (added 2026-02-09)
  - Tasks assigned priority: Critical, High, Normal (default), Low
  - Wyvern automatically assigns priorities during analysis
  - Drake sorts tasks by: Priority DESC → Dependency Level → Complexity ASC (`ReadyTaskScheduler`, TASK-340)
  - Manual override via Dragon tool: `set_task_priority`
  - Priority guidelines:
    - **Critical**: Blocking tasks, infrastructure, project setup
    - **High**: Core features that are important but not blocking
    - **Normal**: Standard features and functionality (default)
    - **Low**: Nice-to-have features, polish, documentation (README, etc.)
  - Dependencies always take precedence over priority
- **Specification history** (TASK-226): a specification's id (the key of its event history) is saved in the features
  sidecar (`specificationId`, `Specification.IdStored`) and settled by `SpecificationService.EnsureIdAsync`: on a first
  load without one, `SpecificationEventService.GatherHistoryAsync` copies the history recorded under older per-load ids
  (found by name, content-hash chain and feature id, through `DataStores.SpecificationEventScan`) under a new id. An approval is recorded too (TASK-233, `ProjectService.SpecificationEvents`, naming the session's person). Saves
  through `SpecificationService` (REST, definitions) are recorded like Dragon's; `view_specification_history` reads a
  specification the session did not load; `Project.Tracking.SpecificationId` mirrors the id
- **One edit at a time per project** (TASK-075): `SpecificationService` gates each project's load-modify-save (one
  `SemaphoreSlim` per project folder, shared by every instance). The REST feature endpoints edit inside
  `WithSpecificationAsync`, and `SaveContentAsync` / `AppendDefinitionAsync` take the same gate, so concurrent REST
  edits never save over each other. Single server
- **An unreadable features or records file is an error, never empty** (TASK-343): `specification.features.json` and
  `project-conventions.json` that do not parse throw `ProjectFileUnreadableException` on load, and no save goes over one
  (`PersistFeaturesAsync` checks first; a text update calls `SpecificationService.EnsureReadable` before writing). REST
  answers 409, Wyrm and the analysis do not run on it, the lifecycle layer and the plan keep what they rendered, and the
  project's error message names the file until it reads again. Both are written through `AtomicText`, which retries the swap
  for a moment while a reader holds the file open (Windows)
- **One way to add or remove a feature** (TASK-386): `SpecificationService.AddFeatureAsync` / `RemoveFeatureAsync`, for
  Dragon's tools and REST alike: the rules (`FeatureValidator`), Draft only for a removal (409 over REST), the save and the
  history event. Read features with `LoadFeaturesAsync` / `CountFeaturesAsync`, never by parsing the file, and sort them by
  `PriorityRank`
- **Only Ready features are built** (TASK-381): Wyvern plans them, Wyrm reads them, and a proposed decision holds the analysis
  only on one of them. Drafts are named to both as not to build (`Wyvern.DraftsSection`), and a task a reply links to one is
  unlinked. A Draft becomes Ready in chat (`process_features` `promote`) or with `POST .../features/{featureId}/ready`, which
  also has the project analysed; approving names the drafts left out
- **A held copy never saves over newer changes** (TASK-244): Dragon's feature tools (`manage_feature`, `delete_feature`,
  `process_features`) run inside `SpecificationService.EditAsync`, which takes the same gate and reads the text and
  features again first. Dragon's `manage_specification update` is refused when the file's text is not the one the session
  holds (a definition written from an answer, a REST edit, another session), its copy is read again and the reply
  carries the current text to redo the change on; otherwise it keeps the features and version on disk. Wyvern
  re-applies only what its analysis changed (task ids, assignment, branch) to the features on disk
- **Specification Version Tracking** (added 2026-02-26)
  - Specifications track version number and SHA-256 content hash
  - Kobolds capture spec version when assigned, detect changes before execution
  - Automatic reload of specification context when version changes: every run path checks before its first model
    call, against the specification text the Kobold was given (`Kobold.AssignTask`'s `specificationText`), and a
    change replaces only that text, keeping the constraints block and everything else Drake put around it; the plan's
    file list (`Drake.UpdateKoboldSpecificationWithPlan`) replaces only the structure section (TASK-297). A run resumed
    from its conversation checkpoint whose restored user messages hold no copy of the current specification text is
    told the specification changed, with the current specification context, constraints included, ahead of its resume
    message (`Kobold.SpecificationChangeNote`, TASK-320); one already told is not told again. The check, the replacement and the
    note are `SpecificationWatch`'s (TASK-335)
  - Tasks record which spec version they were created for
  - Features file (`specification.features.json`) stores version metadata:
    ```json
    {
      "specificationVersion": 2,
      "specificationContentHash": "abc123...",
      "features": [...]
    }
    ```
  - Dragon tool: `view_specification_history` shows version history
  - Prevents specification drift during active project execution

### Streaming Configuration

Streaming can be configured per-agent via `AgentOptions`:

```csharp
var options = new AgentOptions 
{
    EnableStreaming = true,              // Enable streaming mode (default: false)
    StreamingFallbackToSync = true       // Auto-fallback on failure (default: true)
};
```

Dragon agent uses streaming by default for better UX. Streaming provides:
- **Lower perceived latency** - First tokens appear immediately
- **Better user experience** - Progressive text display feels more responsive
- **Seamless fallback** - Automatically uses non-streaming if provider doesn't support it

### Environment Variables

```bash
# Required API keys (set based on which providers you use)
OPENAI_API_KEY=sk-...
ANTHROPIC_API_KEY=sk-ant-...
GOOGLE_API_KEY=...
AZURE_OPENAI_API_KEY=...
GITHUB_COPILOT_TOKEN=...
ZAI_API_KEY=...                      # Z.AI provider (ZHIPU_API_KEY is read when it is unset)

# Local inference servers (optional)
VLLM_BASE_URL=http://localhost:8000
SGLANG_BASE_URL=http://localhost:30000
LLAMACPP_BASE_URL=http://localhost:8080

# Environment selection
ASPNETCORE_ENVIRONMENT=Development|Production
```

### Sign-in pieces (TASK-111)

- **OAuth routes** (TASK-110) are Birko's `MapOAuthServer` (Birko.Security.OAuth.Server.AspNetCore): `/token`,
  `/device_authorization`, `/device/approve`, `/authorize`, and `/register` (+ `/register/{id}/disable`) when
  `Authentication:OAuth:AllowDynamicRegistration`, gated by `manage_users`. `ServiceAccounts` holds DraCode's two hooks:
  `ShapeToken` (a `client_credentials` token's `sub` is `service:<client name>`, with a `name` claim; the scope is the
  grant's, space-delimited, which `ClaimsCurrentUser` splits) and `RecordOwnerAsync` (the registering admin owns the
  key, TASK-162; should it fail, Birko deletes the client and sends no 201). Token responses carry `no-store`; a bad
  client authenticated with HTTP Basic is a 401 with a Basic challenge. An approved device code gives tokens once, with at
  most its approver's permissions (TASK-348, Birko TASK-1148: `ResolveUserScopes`, required); a code from `/authorize`
  carries at most the signed-in user's, by the same option (TASK-362, Birko TASK-1149). A service token lives
  `Authentication:OAuth:AccessTokenLifetimeSeconds`

- **GitHub web sign-in** uses Birko's `IOAuthStateStore`, `IOAuthCodeExchanger` and `IGitHubUserClient`. The allowlist and
  user provisioning stay in `GitHubFederationService`.
- **Renewing** (TASK-366). `/auth/refresh` follows today's configuration: a person taken off the allowlist, or any with GitHub
  sign-in off, is signed out of every session (an access token already out lives to its expiry), and changed roles
  apply. `/token`'s refresh grant does the same for a device or app they approved, and never renews a sign-in session. `DefaultRoles` replaces the built-in `user`; it used to add to it. Read it through `Roles()`.
- **Signing out and several tabs** (TASK-401). A logout ends its one session (`FederatedSessions.RevokeAsync`, Birko's
  `RevokeRefreshTokenAsync`): the token is forgotten, so a late renewal with it is only refused. A renewed (used) token
  presented again still ends every session of the person, so the web client's tabs share their tokens
  (`followOtherTabs`) and refresh one at a time under a browser lock: renew only through `authSession`. Token lifetimes are
  `Authentication:OAuth`'s; `Authentication:Jwt:ExpirationMinutes` / `RefreshExpirationDays` are gone, with a startup warning.
  GitHub failing after the code was exchanged is a 502 `github_unavailable`
- **State.** A sign-in's state is tied to the browser that started it, through the `kl_github_signin` cookie (HttpOnly,
  Lax, path `/auth/github`), and lives five minutes.
- **Scope.** The default scope is `read:user user:email`. A private public email falls back to the verified primary one.
- **On a public URL** (TASK-275, `PublicAccess`):
  - **Allowlist.** `Authentication:GitHub:AllowedGitHubIdsCsv` takes several ids as one comma-separated string,
    added to `AllowedGitHubIds`. A non-number refuses to start.
  - **CORS.** Only `KoboldLair:Network:ClientOrigins`, with sign-in on or off (TASK-380); with none
    set, the origin of GitHub's `PostLoginRedirectUri` when GitHub sign-in is on (TASK-279: with it off the shipped
    redirect, the server's own port, refused the local client); with neither, loopback origins only, with a startup
    warning.
  - **Proxies.** `X-Forwarded-For` and `-Proto` are believed only from `KoboldLair:Network:TrustedProxies` (and
    `Birko:ForwardedHeaders`; Birko's `AddBirkoForwardedHeaders`). Behind a TLS proxy a request is then https, so the
    sign-in cookie is `Secure`. None listed trusts nobody.
  - **Open-access guard.** With sign-in off, a server bound to any non-loopback address answers 503 and stops with exit
    code 1, naming the settings, unless `KoboldLair:Network:AllowOpenAccess` is set. A loopback run and the daemon are
    unchanged.
  - **Compose.** `KOBOLDLAIR_SERVER_URL` and `KOBOLDLAIR_CLIENT_URL` (default the localhost ports) feed the callback,
    the post-login redirect, the client's `ServerUrl`, the client origin and the device verification URL.
    `KOBOLDLAIR_GITHUB_ALLOWED_IDS` replaced `KOBOLDLAIR_GITHUB_ALLOWED_ID`, and `KOBOLDLAIR_TRUSTED_PROXIES` is
    optional.
- **Daemon loopback bypass.** Switched by `Authentication:Daemon:LoopbackBypass` and applied by Birko's
  `UseBirkoLoopbackBypass`. It decides per request from the addresses Kestrel actually bound, so a bind to every
  interface enforces the token, whatever `urls` says. Never enable it behind a reverse proxy on the same machine.

### WebSocket Endpoints

- `/wyvern` - the web client's commands (TASK-137; its task delegation commands were retired by TASK-328), and `ping`: `{ type: "command", id, command,
  data }`, on Birko's `WebSocketCommandRouter`. Every reply carries the request's id. A handler's expected error
  (`WebSocketCommandException`) is sent as written; an unexpected one only as "failed unexpectedly (error ref XXXXXXXX)",
  and the server log carries the full exception under the same reference. Every command is mapped with the rule for who
  may use it (`WebSocketCommandHandler.AccessRule`, TASK-344): a project command answers another owner's project as not
  found, and a change takes `manage_projects` (`retry_analysis`: `execute_agents`); `configure_provider` takes
  `manage_config`, as does setting a provider with Keeper's `user_settings` (`CouncilPermissions`); the
  figures over every project take `view_all`; the lists hold only what the caller sees
- `/dragon` - Dragon requirements gathering chat (multi-session support)
- `/kobold` - starts a run and streams it, like `POST /api/v1/runs`. Starting one takes `execute_agents` on both, and
  another owner's project is answered like an unknown one (`IKoboldRunModeHandler.TargetVisible`, asked before the run is
  registered; TASK-346). A run started directly (TASK-384):
  - **Always ends.** The handler publishes the run's end and completes it whatever happened: planning failed, no place, or
    a parallel plan, whose batches report under the run's id. A project run ends as its task did, after its checks and
    commit. `Kobold.AssignRunId(id, endsRun: false)` leaves the end to
    the caller.
  - **One Drake per area.** A project run works through the pipeline's Drake (`DrakeFactory.HoldDrake`, which keeps it from
    being removed). `Drake.ExecuteTaskAsync` claims its task first, so a task runs once whoever starts it, and a Drake
    does not reload its file while one of its tasks is claimed.
  - **Ad hoc:** the work is committed before the run reads complete. Once the Kobold ran, its worktree and branch are
    kept, and a worktree with uncommitted work is never pruned.
  - Both take `Iterations:MaxKoboldIterations`.
- Token auth: `ws://server/dragon?token=your-token`
- Keep-alive: 30 seconds

### Dragon Multi-Session Support

Dragon supports multiple concurrent sessions per WebSocket connection with automatic reconnection:
- **Session Management**: `ConcurrentDictionary<string, DragonSession>` tracks sessions
- **Session Timeout**: 10 minutes of inactivity before cleanup
- **Message History**: Up to 100 messages stored per session for replay
- **Conversation Persistence**: History saved per project folder (`Paths.Output`) in the `dragon_history` table
  (`SqlHistoryRepository`); the user's messages and, since TASK-151, Dragon's
  replies (`DragonRequest.OnResponse`, recorded before the reply is sent)
- **Project Switch** (`select_project { projectId }`, TASK-151): the web dock sends it for the project the person opened.
  The server waits for the session's running request, then makes that project's saved conversation the session history
  and Dragon's LLM context (`ConversationFromHistory`: starts with the user, alternates, ends with Dragon), works in the
  project folder, and answers `project_selected` followed by the conversation replayed (`isReplay`). Only the caller's
  own projects; any other id gets an `error` with `errorType: project_not_found`. A selected project's conversation
  replaces the welcome
- **Home conversation** (`select_home`, TASK-149): the homepage's Dragon, with no project. The user's own conversation,
  stored per owner (`dragon_history` row `home:<sub>`, or `{ProjectsPath}/.home/<sub>/dragon-history.json`), answered
  with `home_selected` and replayed; an empty one starts with the welcome. While home, every message is saved there,
  even after the chat creates a project and Dragon's folder moves to it; the new project's own conversation starts
  empty. `specification_created` goes out after the project is registered and carries its `projectId`.
  Registering runs at the end of every turn, also one nobody received, stopped, timed out or failed
  (`DragonRequest.OnTurnEnded`, TASK-374)
- **A project's name gives it a folder of its own** (TASK-363, `SpecificationService.NameProblem`): a name whose folder would
  be empty, or start or end with a dot, is refused by REST, Dragon and `ProjectService.CreateProjectFolderAsync`.
  `view_workspace` stays in the project's folder and names a link without opening it. `/wyvern`'s
  `update_project_config_full` checks both sections before setting either: `ProjectConfigValidator`, a known sandbox
  mode, and external paths under `ResolveExternalPath`'s rules
- **Context Isolation**: both routes leave Dragon with only the new project's conversation. `select_project` (above)
  rebuilds it at once. The chat-driven route (Dragon's spec tool loading another project, `OnProjectLoadedAsync`) loads
  the new history and sets `PendingContextReset`; after the reply that announced the switch,
  `ApplyPendingContextReset` rebuilds the context from that history (TASK-180). Both key a project's history by its
  `Paths.Output`. In a workspace (a session whose client sent `select_project`, `SelectedByClient`) the chat route
  does not switch: the session keeps the opened project and the client gets `project_switch_offered { projectId,
  projectName }`, which the dock shows as "Open <name>" / "Stay here"; opening is the client's own `select_project`
  (TASK-190). A new spec Dragon writes there is offered the same way
- **One way to another project** (TASK-379): a session's folder changes only in `OnProjectLoadedAsync` (a load, an import, a
  specification written elsewhere), `select_project` and `select_home`; `ResolveProjectFolder` only answers. A workspace
  stays and is offered the switch. The first project a chat loads keeps its saved conversation, what was said before after it
- **A session's connection can change** (TASK-379): what goes to the client while Dragon works is sent to
  `_sessionWebSockets`' socket of that moment (`SetMessageCallbacks`, `DragonRequest.Socket`), never one captured earlier
- **Unread notifications on opening** (TASK-379): after `select_project`, and a resume, the project's newest five unread ones
  are sent (not the decisions, which have cards) and the dock shows each as a line; they stay unread for the bell and Needs you
- **Seeing is not changing** (TASK-370): `view_all` (`IsAdmin` on a session or caller) only shows every project. What is kept
  beside a project, its Dragon conversation and its notifications' read marks, changes only for its owner or a holder of
  `manage_projects` (`DragonService.MayChange`, `ProjectVisibility.MayChange`), as does stopping another's reply. A
  viewer's chat about another's project is not saved. The `viewer` role holds `view_all` and `view_own` (every REST read)
- **A deleted or reset project's conversation goes with it** (TASK-368): the `dragon_history` row is keyed by folder, so the
  next project of that name opened with it. `ProjectService.Cleared` tells the open sessions and the notification service
  to let go first; anything else holding a project's data in memory subscribes too. `keep_history` keeps a reset's
- **What a reset keeps** (TASK-375): the specification, its features (those begun go back to Ready, without tasks and
  branch) with their decision ledgers, and answers about the whole project; the task and plan rows and the decisions of
  tasks go. Git branches stay, and a rebuilt feature gets a new one (`feature/…-2`), never the old build's. A features
  file that does not parse refuses the reset
- **A receipt under each reply** (TASK-234): Birko agent hooks on Dragon and its council record every tool call of the
  turn (`TurnLedger`, `DragonSession.Ledger`, started by `DragonRequest.OnStarted`); `TurnReceipt.Build` classifies each
  tool and action as a change, a read or neither (an unclassified tool counts as a change) and `dragon_message` carries
  `receipt` { summary, changes, failed } ("Nothing was changed." or who changed what) and `sources` (the read tools'
  output, cut at 12,000 characters), sent, saved and replayed; the dock shows the line and each source folded. Add a new
  council tool to `TurnReceipt`'s tables (a test fails until it is)
- **One reply at a time** (TASK-187): `DragonRequestQueue` runs a session's messages in the order they came; one sent
  while Dragon is still answering is taken up when that answer ends (each request ends with `dragon_status`
  `complete` or `error`), and the dock shows it waiting. Sending never cancels. A running reply is stopped, its model
  call, tools and council members with it (TASK-079; a write in progress finishes first):
  - when the person stops it (TASK-250, reversing TASK-187's "a running one cannot be stopped"): the dock's chat button
    reads Stop while Dragon answers and the input is empty (Birko's `b-chat` busy mode, TASK-1071) and sends
    `stop_reply`; `/wyvern`'s `cancel_dragon_request` drops the waiting messages and stops the running reply too, for the
    session's owner or an admin only (`DragonService.MayControlSession`; anyone else is told nothing was found). The turn
    is kept as the person's message and Dragon's "Stopped by you before answering." (`DragonRequestQueue.StoppedNote`)
    in Dragon's context and the saved history, sent as `dragon_message` with `stopped: true` and the receipt of what ran;
    the messages behind it are answered next;
  - when it runs past `KoboldLair:Limits:DragonRequestTimeoutSeconds` (600; 0 means no limit), and the person is told
    so (`error` of type `timeout`, with the receipt of what ran, `DragonRequest.BuildReceipt`);
  - when the server stops;
  - when its session is cleaned up after its inactivity. Nothing is sent to a session that ended.
- **No Client localStorage**: Client has no persistent storage for sessions; server is source of truth
- **The config first** (TASK-280): the web client reads the client host's `/api/config` (the server's address) before
  anything asks the server. `app-shell-init.ts` defines `<kobold-lair-shell>` (`defineShell()`) only after
  `configService.init()`, since its header's bell and pill fetch as they render, and they had asked the built-in default
  `localhost:57087`, the token with them. Birko's `ApiClient` fixes its base URL when made, so a client made earlier
  keeps the wrong address
- **Dragon cannot start** (TASK-256): the server sends `error` of type `configuration` ("Dragon could not start: …")
  and closes; the dock stops reconnecting and shows the reason (phase `unavailable`, "not started"); opening a project
  tries again. The dock never sends on a closed socket
- **Without sign-in, projects are shown locally** (TASK-380, `LocalAccess`): `/api/v1` is mapped with sign-in off too, and a
  request made on the server's own machine, to a loopback name and through no proxy, runs as the local user
  (`LoopbackOwnerSub`, every permission); any other gets 401. A browser request or socket of another site's page is refused
  (403), by the client host for its socket proxies as well (`ownPagesOnly`). In the web client ask `mayUseApi()`, not
  `getToken()`, before calling the API
- **Without sign-in** (TASK-252): the web dock connects without a token when `/api/config`'s `authRequired` is false (the
  server's `Authentication:Jwt:Enabled` off, a local run's default), as the screens do (TASK-113); with it on, a
  signed-out browser is sent to sign in
- **Cleanup**: Automatic cleanup timer runs every 60 seconds
- **Reconnection**: Sessions persist across disconnects; message history replayed on reconnect (`?sessionId=`, which the
  client host's proxy forwards since TASK-151 — Birko's `MapWebSocketProxy` with `ForwardQueryParameters` since TASK-140, `ServerSocketProxies`; a session the server no longer has, or another person's, an admin asking included (TASK-345), gets `session_not_found`)
- **Message Types**: `session_resumed`, `dragon_message`, `dragon_thinking`, `dragon_typing`, `specification_created`, `error`, `dragon_reloaded`, `project_notification`, `decision_answer_result`, `project_selected`, `home_selected`, `project_switch_offered`; the client sends `select_project` to follow a project, `select_home` for the home conversation, `answer_decision`
  to answer a decision card, and `stop_reply` to stop the running reply

### Data Storage Locations (Consolidated Per-Project Folders)

The projects path is configurable via `appsettings.json` under `KoboldLair`:
- `ProjectsPath`: Where projects are stored (default: `./projects`)

```
{ProjectsPath}/                       # Configurable, defaults to ./projects
    projects.json                     # UNIFIED project registry (includes config + metadata)
    {sanitized-project-name}/         # Per-project folder (e.g., my-todo-app/)
        specification.md              # Project specification
        specification.features.json   # Features + version metadata (wrapped format)
        wyrm-recommendation.json      # Wyrm pre-analysis recommendations
        project-conventions.json      # Wyrm's lasting records: conventions, vocabulary, hard choices (TASK-215)
        conventions.md                # The same, rendered for people
        analysis.md                   # Wyvern analysis report (human-readable)
        analysis.json                 # Wyvern analysis (machine-readable, persisted)
        tasks/                        # Task files subdirectory
            {area}-tasks.md           # Task files (e.g., backend-tasks.md)
            EPIC-001-{name}/          # The plan rendered in the lifecycle layout, read-only (TASK-212, lifecycle layer on)
            README.md, .plan-ids.json # Its dashboard and its fixed numbers
        workspace/                    # Generated code output
        kobold-plans/                 # Implementation plans
            {plan-filename}-plan.json # Machine-readable plan
            {plan-filename}-plan.md   # Human-readable plan
            plan-index.json           # Plan lookup index
        planning-context.json         # Shared planning context
        dragon-history.json           # Dragon conversation history (server-persisted)
        notifications.json            # Project notifications: unread, plus the newest 50 read (TASK-159)
        .worktrees/                   # Git worktrees for parallel feature branch execution
            feature-abc-name/         # Isolated worktree per feature branch
provider-config.json                  # Provider configuration
user-settings.json                    # User runtime settings (agent providers)
```

### Which database (TASK-200)

Every repository gets its store from one Birko `IStoreFactory` (TASK-990's unified factory), built by
`RepositoryFactory.StoreFactoryFor(DataStorageConfig)` — one per database for the process — from
`KoboldLair:Data:Provider` (`SqLite`, the default; `PostgreSQL`; `MongoDB`; `InMemory` for tests) and
`KoboldLair:Data:ConnectionString` (an Npgsql string, `mongodb://host:port/db`, or a SQLite file; for SQLite without one,
`SqLitePath` under `ProjectsPath` as before; none for `InMemory`, which refuses one, TASK-251). Repositories hold a `StoreRepository<T>` (`Data/DataStores.cs`); what only SQL
has runs behind a check: column repair only where there is a SQL connector, aggregation through `IAsyncAggregatableStore`
(else in memory). Each `Sql*Repository` keeps a `dbPath` constructor for SQLite. Run records (TASK-185, `runs`,
`SqlRunRepository`) are written by `RunRegistry` when a record changes and loaded at startup, the newest up to its cap;
a run left in flight reads Failed, "server restarted". The service-key registry
and the specification event store come from the factory too (TASK-228): `DataStores.EventStore` is Birko's
`GetEventStore` with the SQL and MongoDB overrides (`__Events` on SQL, `MongoDBEventStore` on MongoDB, Birko's generic one
on InMemory), and `SpecificationEventService` retries a version another writer took up to `MaxAppendAttempts` (32) times
with a short random pause. The OAuth stores come from the factory too (TASK-230, Birko TASK-1013):
`AddKoboldLairOAuthStores(factory)` (`Auth/OAuthStores.cs`) registers Birko's `AddOAuthServerStores(IStoreFactory)`, which
claims codes and refresh tokens atomically on every backend and keeps the SQLite stores' table and column names (an
existing database is read as it is), adds the refresh-token `ClaimsJson` column an older SQL table lacks, and
`OAuthClientNames`, which reads every client through the factory (the store's `GetByNameAsync` is exact; a key's name is
checked in any case). Nothing references `Birko.Security.OAuth.Server.SqLite` or `.InMemory` any more; a test's
in-memory OAuth is the InMemory factory. Birko TASK-1023: tables the factory stores create fresh have no index on
ClientId / token hash yet. There is no JSON backend (TASK-227): every store is
registered on the database, and a configuration still setting `KoboldLair:Data:DefaultBackend` to anything but `SqLite`
refuses to start (`DataStorageConfig.EnsureSupported`, checked on start and by `StoreFactoryFor`) with a message naming
`KoboldLair:Data:Provider`. Test hosts run on a temporary SQLite file under their own `ProjectsPath`.

**Configuring each database** (TASK-229), under `KoboldLair:Data` (or `KoboldLair__Data__Provider` /
`KoboldLair__Data__ConnectionString` in the environment):

```json
{ "KoboldLair": { "Data": { "Provider": "SqLite", "SqLitePath": "koboldlair.db" } } }
{ "KoboldLair": { "Data": { "Provider": "PostgreSQL", "ConnectionString": "Host=db;Port=5432;Username=kobold;Password=…;Database=koboldlair" } } }
{ "KoboldLair": { "Data": { "Provider": "MongoDB", "ConnectionString": "mongodb://db:27017/koboldlair" } } }
```

- **SQLite** (the default): one file under `ProjectsPath`; the WAL and backup rules below are SQLite's alone.
- **PostgreSQL**: create the database first; the tables are created on first start. Specification history is `__Events`.
  Stored moments are `timestamptz` (TASK-235); on a server whose TimeZone is not UTC, an older database's `timestamp`
  columns must be changed first (the statements `connector.PlanRepair(typeof(X))` lists), before this build writes.
- **MongoDB**: the database and its collections are created on first use; specification history uses Birko's MongoDB
  event store. A collection has its SQL table's name (`projects`, `service_keys`, …): every entity carries .NET's
  `[Table]` (`System.ComponentModel.DataAnnotations.Schema`, written `[Schema.Table(...)]`), which every Birko store
  reads, never Birko's SQL `[Table]`, on which MongoDB fell back to the class name (TASK-247, `StoredNamesTests`).
- On either, the OAuth stores live in that database too (TASK-230); no SQLite file is made.

**A `projects.json` from before the database** (TASK-406, `JsonToSqlMigration.RunOnceAsync`) is moved at startup through the
server's own repositories, so its projects show at once, in the configured database, with their own creation times.
`<SqLitePath>.migrated` is written only when everything was moved; otherwise the next start tries the rest, leaving what the
database holds as it is and a project deleted meanwhile deleted (`.migrated.partial`). Delete the marker to move the file
again, as a server on another database that upgraded before this must.

**A text longer than its column** (TASK-403): PostgreSQL refuses it, and SQLite does not, so nothing local shows it. A text a
person or a model writes gets no `[MaxLengthField]`, or is cut to it when the whole is stored elsewhere (`PlanEntity.Fit`: the
plan's JSON is what a load reads). `Project.Tracking.WyvernId` is the project's id, not its name.

`EveryStoreOnEveryDatabaseTests` writes every store (OAuth clients included) through one factory and reads it back through a second (as a restart
would), on SQLite and InMemory always and on PostgreSQL / MongoDB under Birko's live-test variables: `BIRKO_PG_HOST`
(`BIRKO_PG_PORT`, `BIRKO_PG_USER`, `BIRKO_PG_PASSWORD`) and `BIRKO_MONGO_HOST` (`BIRKO_MONGO_PORT`), each on a fresh
database dropped afterwards; skipped when unset, failed instead under `BIRKO_REQUIRE_LIVE`. The local containers are
Birko's (`birko-live-pg` on 5432, `birko-live-mongo-standalone` on 27018).

### SQLite Database Runs in WAL (TASK-177) — SQLite only

Every store opens `{KoboldLair:ProjectsPath}/{Data:SqLitePath}`: `DataStorageConfig.ProjectsPath` is set from
`KoboldLair:ProjectsPath` when the options are built (TASK-163), so a store built early gets the same file.

Every store on `koboldlair.db` (the `Sql*Repository` classes, the event store, the OAuth stores, all through the store
factory) builds its settings
through `SqliteDatabaseSettings.For(dbPath)`, which returns `SqLiteSettings`, so Birko switches the file to WAL on first
use. Never pass plain `PasswordSettings`: Birko caches one connector per file and the first store decides the journal
mode for all, and on the rollback journal a pooled handle can read a table another connection created as empty, with no
error. `SqliteJournalModeTests` guards each repository.

- The mode is stored in the file and stays after the server stops.
- Recent commits live in `koboldlair.db-wal` beside the database, with `koboldlair.db-shm`. **A backup or copy must take
  all three files** (or run `PRAGMA wal_checkpoint(TRUNCATE)` first); copying only the `.db` can lose recent writes.
- WAL needs shared memory, so keep the database on a local disk, not a network share.

### Git Workflow (Automatic Feature Branch Management)

Git runs on Birko.VersionControl.Git's `GitService` (TASK-132, Birko TASK-534/1049/1051); `ProjectGit` adds what
DraCode's callers act on:
- answers that never throw (`TryCreateBranchAsync`, `TryCreateWorktreeAsync`, `TryRemoveWorktreeAsync`,
  `HasUncommittedChangesAsync`, which is false for a folder that is gone);
- the commit with KoboldLair's author and the three outcomes (`CommitChangesAsync`, `CommitFilesAsync`);
- the server's options (`ServerOptions`): KoboldLair is the committer of every commit and merge, over any git
  configuration, so a server user with none commits (TASK-270, Birko TASK-1091); the author stays the Kobold;
- `CreateFeatureBranchName`;
- the Git tab's branch list and per-file diff, in the JSON the client reads;
- the repository's own base branch (`GetBaseBranchAsync`, TASK-372): `origin`'s default branch when it is here too, else the
  first of `main`, `master`, `develop`, `trunk`, else the checked-out one. The Git tab, a merge, the CHANGELOG entry and
  Sentinel's tools (`BaseBranchTool`, when a call names no target) use it; never write `main` for it. A project KoboldLair
  creates is on `main`.

Commit a list of files only with `CommitFilesAsync`: what else is staged stays out of it. Delete a merged branch with
`TryDeleteMergedBranchAsync`, which asks the base, not the branch checked out. A git route asks `IsGitInstalledAsync` first
(TASK-405).

Birko's merge normally refuses a working tree with local changes. A project's repository holds KoboldLair's own
changing files, so the server turns on `MergeWithLocalChanges`: git judges the local changes, and a merge that would
overwrite one is refused (409 `merge_failed`) with nothing changed.

KoboldLair manages git automatically throughout the project lifecycle:

```
1. INIT (automatic)           ProjectService.CreateProjectFolderAsync()
   └→ git init -b main        When project folder is created, also inside another repository (TASK-376); a project
                                already living in the outer one stays there, with a warning at each start

2. BRANCH (automatic)         Wyvern.AssignFeaturesAsync()
   └→ git branch feature/{id}-{name}    Per feature, from the checked-out branch

3. WORKTREE (automatic)       WorktreeManager.SetupFeatureBranchWorktreeAsync() (TASK-341)
   └→ git worktree add .worktrees/{branch} {branch}
   └→ Kobold workspace → worktree/workspace/ (an imported project's source folder in the worktree, TASK-355)
   └→ .worktrees/ ignores itself in git, so a commit in the repository's own folder never takes it in
   └→ Parallel-safe: each feature branch gets isolated copy

4. COMMIT (automatic)         Drake.CommitTaskCompletionAsync()
   └→ git add -A && git commit   In worktree (or main if no feature)
   └→ Author: Kobold-{agentType}
   └→ Conventional commit format with task metadata

5. CLEANUP (automatic)        WorktreeManager.ReleaseWorktreeAsync() (TASK-168)
   └→ git worktree remove       Only when nothing is lost: kept while its commit failed, its task waits on a
                                decision, another run of the feature uses it, or it holds uncommitted work (a run
                                stopped by a shutdown, a failed run); the feature's next run reuses it, and the run
                                that commits and leaves it clean removes it

6. NOTIFY (automatic)         ProjectNotificationService
   └→ Feature complete → notification persisted to notifications.json, under the project's name
   └→ Told after each task save (TASK-351, DrakeFactory.UpdateFeatureProgressAsync, FeatureProgress) from every area's
      saved task files: InProgress once a task was started, Completed when all are done or cancelled, saved in the
      features file; a task counts once its commit is made, and an unreadable area changes nothing. The offer goes when
      the branch is merged (Git tab or chat) or a task is reopened (RetireFeatureBranch); a deleted branch is not offered
   └→ A fix task, a split part and an added dependency take the feature of the task they come from (TASK-371), so they
      work in its branch; an open fix task holds the feature back, a failed one does not
   └→ Pushed to Dragon client (or on reconnect if offline)

7. MERGE (user-initiated)     Dragon → Sentinel → git_merge tool (or the Git tab, POST .../git/branches/{name}/merge)
   └→ User reviews via git_diff → merges via git_merge → deletes branch
   └→ CHANGELOG (TASK-216, lifecycle layer on): ProjectService.RecordMergeInChangelogAsync records the feature owning
      the branch under "## [Unreleased]" (ProjectChangelog: its built decisions or done tasks, "(in part)" while
      work is open, fixes under "### Fixed"; a later merge rewrites the entry), committed when LifecycleCommits is on
```

**External Projects**: For imported codebases (`IsExistingProject=true`), git operations target the external `SourcePath` (e.g., `C:\Source\MyApp\`) instead of the KoboldLair metadata folder. Worktrees are created under the external repo's `.worktrees/` directory.
- **From the import on** (TASK-355): an imported project's agents are on at once, as a created one's; they used to wait for
  the next server start. Its feature branches are made in its own repository (`Wyvern` got KoboldLair's folder), so its
  tasks work in worktrees, never on the person's checked-out branch.
- **Where the code is.** `ProjectWorkspace.InWorktree` gives a run's folder in its worktree: the source folder, which may be a
  subfolder of the repository, or `workspace/` for a new project. The Kobold, a parallel run's batches, the planner of a
  revision and orphan recovery's checks all use it.
- **No branches when code refers outside the repository** (`ProjectWorkspace.HasFeatureBranches`: a discovered reference
  such as `../../Shared`): a worktree is deeper than the source, so such references would not resolve and nothing would
  build. That project's tasks work and commit in the source folder, on the branch checked out there.

**Parallel Safety**: Multiple Drakes can work on different feature branches simultaneously. Each gets its own git worktree (isolated filesystem copy sharing the same `.git` object store). No branch checkout conflicts.

### Project Data Structure (projects.json)

Unified format combining project metadata and agent configuration:

```json
[
  {
    "id": "uuid-here",
    "name": "my-project",
    "status": "Analyzed",
    "executionState": "Running",
    "paths": {
      "specification": "./my-project/specification.md",
      "output": "./my-project/workspace",
      "analysis": "./my-project/analysis.json",
      "taskFiles": {
        "backend": "./my-project/tasks/backend-tasks.md"
      }
    },
    "timestamps": {
      "createdAt": "2026-02-04T00:00:00Z",
      "updatedAt": "2026-02-04T07:00:00Z",
      "analyzedAt": "2026-02-04T06:00:00Z",
      "lastProcessedAt": "2026-02-04T06:00:00Z"
    },
    "tracking": {
      "pendingAreas": [],
      "errorMessage": null,
      "lastProcessedContentHash": "abc123",
      "specificationId": "spec-uuid",
      "wyvernId": "wyvern-uuid"
    },
    "agents": {
      "wyrm": { "enabled": true, "provider": null, "model": null, "maxParallel": 1, "timeout": 0 },
      "wyvern": { "enabled": true, "provider": null, "model": null, "maxParallel": 1, "timeout": 0 },
      "drake": { "enabled": true, "provider": null, "model": null, "maxParallel": 1, "timeout": 0 },
      "koboldPlanner": { "enabled": true, "provider": null, "model": null, "maxParallel": 1, "timeout": 0 },
      "kobold": { "enabled": true, "provider": "zai", "model": null, "maxParallel": 4, "timeout": 1800 }
    },
    "security": {
      "allowedExternalPaths": [],
      "sandboxMode": "workspace"
    },
    "metadata": {}
  }
]
```


**Agent Config Fields:**
- `enabled` - Whether this agent is active for the project
- `provider` - LLM provider override (null = use global default)
- `model` - Model override (null = use provider default)
- `maxParallel` - Maximum concurrent instances of this agent type
- `timeout` - Timeout in seconds (0 = no timeout)

**Security Modes** (`SandboxModes`, enforced since TASK-246 for the file tools and commands alike):
- `workspace` (the default): the project's own folders only, network on.
- `relaxed`: the same plus the granted external paths (`Drake.GrantedPathsFor`), network on.
- `strict`: the project's own folders only, and no network for commands.

Granting a path to a project in `workspace` mode moves it to `relaxed` (the reply says so). At startup, a project already
holding grants in `workspace` mode moves to `relaxed` once (`ProjectService.RelaxProjectsWithGrantedPathsAsync`).

Dragon and its council follow the same rule (TASK-364, `SandboxModes.OutsideFolders`: an imported project's source always,
the granted paths only in `relaxed`), read again at the start of each turn, so a revoked path is closed to every open
session. A path is revoked with or without a separator at its end.

**Commands** (TASK-245): a Kobold's `run_command` (`Kobold.Agent.CommandSandbox`, set by Drake), a verification step
(`VerificationCheckRunner`) and Drake's check after each task (`Drake.RunVerificationStepsAsync`, TASK-278) run in
`ProjectCommandSandbox`, on Birko's `ICommandSandbox` (Birko TASK-1076); both checks start a step through
`VerificationShell.RunAsync`:
- **Every OS.** A clean environment (`CommandEnvironment`): PATH, locale and what a Windows process needs, none of the
  server's variables or secrets. HOME, TEMP and every package cache (npm, NuGet, pip, dotnet) are in the project's
  `<Paths.Output>/.sandbox`, never shared between projects; the folder ignores itself in git (TASK-396).
- **Ad-hoc runs** (TASK-350, `ProjectCommandSandbox.ForAdHoc`): the same, with the run's worktree in place of the project
  folder and HOME and the caches in the caller's `.koboldlair/.sandbox`, which ignores itself in git. Under bubblewrap the
  caller's `.git` is not visible, so git commands do not work there; KoboldLair makes the commit.
- **Linux, where bubblewrap runs** (`BubblewrapSandbox.IsAvailable`): only the project folder, an imported project's
  source and (in `relaxed`) the granted paths that exist are writable, the system folders read-only, nothing else visible; no
  network in `strict`.
- **Elsewhere** (Windows, or a container refusing user namespaces): the clean environment only, with a startup warning.
  `KoboldLair:Security:RequireCommandSandbox` refuses the commands instead.
- **Where it shows.** The project view carries `sandboxMode` and `commandSandbox` (`bubblewrap` or `environment`), shown
  on the Settings tab.

**Execution States:**
- `Running` - Normal execution, Drake processes tasks automatically (default)
- `Paused` - Temporarily halted, can be resumed at any time (short-term)
- `Suspended` - Long-term hold, requires explicit resume action
- `Cancelled` - Permanently stopped, terminal state (cannot be resumed)

**Execution Control:**
- Projects can be paused during high system load or debugging
- DrakeExecutionService only processes projects in `Running` state
- Execution state is independent of project status (e.g., InProgress but Paused)
- Use Warden's execution control tools: `pause_project`, `resume_project`, `suspend_project`, `cancel_project`, or
  `PATCH /api/v1/projects/{id}/execution { state }` (TASK-074; owner-scoped, 409 for a change refused)
- Cancellation requires user confirmation and is permanent: `ProjectService.SetExecutionState` refuses any change out of
  Cancelled
- Only a cancelled project can be deleted (`ProjectService.DeleteProjectAsync`, shared by Keeper's `delete_project` and
  `DELETE /api/v1/projects/{id}`, which is 409 otherwise and always removes the project's folder under the projects path)

### User Settings (user-settings.json)

Runtime settings that persist across restarts. Supports per-agent-type provider configuration for Kobolds:

```json
{
  "dragonProvider": "claude",
  "wyvernProvider": "openai",
  "koboldProvider": "openai",
  "koboldModel": null,
  "koboldAgentTypeSettings": [
    { "agentType": "csharp", "provider": "claude", "model": "claude-sonnet-4-20250514" },
    { "agentType": "python", "provider": "openai", "model": "gpt-4o" },
    { "agentType": "react", "provider": "gemini", "model": null }
  ]
}
```

**Resolution precedence for Kobold providers:**
1. `koboldAgentTypeSettings[agentType]` (if matching entry exists)
2. `koboldProvider` / `koboldModel` (global Kobold fallback)
3. `defaultProvider` (system default)

### Planning Configuration

Kobold Planner creates implementation plans before execution:

```json
{
  "KoboldLair": {
    "Planning": {
      "Enabled": true,
      "PlannerProvider": null,
      "PlannerModel": null,
      "MaxPlanningIterations": 5,
      "IterationsPerStep": 10,
      "SavePlanProgress": true,
      "ResumeFromPlan": true,
      "ResolutionFeedback": true
    }
  }
}
```

A plan run may take `Iterations:MaxKoboldIterations` turns (100), or `IterationsPerStep` turns a step when the plan is
longer than that covers (`Kobold.PlanIterationBudget`, TASK-302); a step's `reflect` (every third turn) and
`update_plan_step` turns count in it. `KoboldFactory` sets it as each Kobold's `MaxIterationsPerStep`. It used to be
`min(max / steps + 2, 10) × steps`: a one-step plan had 10 turns, a two-step plan 20, whatever was configured.

### Acceptance Check Configuration (TASK-025)

```json
{ "KoboldLair": { "Verification": { "TaskAcceptanceEnabled": false, "MaxAcceptanceReopens": 2, "MaxFixRounds": 3,
  "MaxAutomaticAttempts": 8 } } }
```

**One budget per task** (TASK-288, `EscalationRouter.Attempts.cs`): every automatic attempt counts on `TaskRecord.AutomaticAttempts`
(with `AttemptHistory`, what each was): a rerun after a run ended unfinished (orphan recovery), an acceptance reopen, a
fix round, a WrongApproach plan revision and a Wyvern refinement. Nothing automatic clears it, a fix task finishing
included. At `MaxAutomaticAttempts` the next attempt is not made: the task waits on a card (an escalation card with no
escalation, its question opening `Drake.AttemptBudgetMarker` and listing the attempts) that never times out; instructions
clear the count and rerun it, "Handle it automatically" fails it for good, also when answered with no Drake holding the
task (its Drake's reconcile applies the stored answer so, TASK-317). With no decision store it fails with
`ErrorClassifier.AttemptsSpentPrefix`, permanent, and recovery files no fix task for it. An escalation card settled automatically ("Handle it automatically", a timeout) past the budget
becomes the budget card, a revision applied by its card's timeout counts as an attempt, and a finished fix never brings back
a task given up on (TASK-393). A split part (`-sN` tag) is not
split again without a person, and a plan run whose model ended its turn with steps open is told once which steps are open
(`Kobold.OpenStepsNudge`) before it ends unfinished; a parallel batch is told only of its own steps (`BatchSteps`,
TASK-325), while its verdict still reads the whole plan, Drake deciding the task from the merged plan (TASK-303).

The same `Verification` section holds the toolchain settings `WyvernVerificationService` reads (`Enabled`,
`TimeoutSeconds`, `AutoCreateFixTasks`, …). `SqlTaskRepository` adds a column an older `tasks` table lacks at startup.

A failed project verification adds its fix tasks to the `verification-fixes` area through `VerificationFixTasks`
(TASK-178), via `TaskTracker` like any area, so Drake loads them from the JSON. One fix per check type stays open: a
re-run that fails again adds a fix only for a check whose earlier fix is Done.

**A changed specification is never lost** (TASK-385): `ProjectService.MarkSpecificationModified` sends every project past its
analysis back to it, one awaiting verification or verified included, and one changed while it is analysed is analysed again
right after. A verification whose project moved on meanwhile records and files nothing. Work that ran for a while moves a
project on only with `TryMoveStatus` / `TryEndVerification`, never with a plain `UpdateProjectStatus`. The method returns
when the change is analysed, or why it is not (not approved, failed, paused, Wyvern off), which Dragon's tools say.

A verification the server's stop cut off leaves no result and files nothing (TASK-358): the project still awaits it, and it runs
again after the restart.

It never loops (TASK-263): a check gives up when:
- it reached `Verification:MaxFixRounds` (3) fixes;
- it fails with the same output right after its fix, or its fix task was cancelled (TASK-397);
- its command cannot run here (exit 127 or 9009, "command not found", "is not recognized as …").

An error in the verification itself gives up after 3 in a row. `retry_verification` takes a project that gave up back to its
verification (`ProjectService.RetryVerification`, by `VerificationGaveUpPrefix`). A check that timed out has failed, whatever
its criterion. Without steps from Wyrm (an empty list too) `VerificationStepDetector` takes them from the build files the code
folder holds, never from the words of the stack. `Verification:Enabled: false` skips every project's verification,
`SkipForImportedProjects` (shipped off) an imported one's (TASK-397).

Then nothing more is filed, the project goes to Failed with a "Gave up" section in its report, and a
`verification_failed` notification shows in the bell and in Needs you. Every task file Drake writes goes through
`TaskStateStore.WriteAsync`, which never saves an empty list over a file that holds tasks (`TaskTracker.FileHoldsTasks`):
Drake never removes tasks, so that save could only destroy ones it failed to load.
A task file (its JSON and its markdown) is saved through a temp file swapped in (Birko's `AtomicFile`, TASK-291), so a
kill mid-save leaves the old file or the new one whole. A JSON that is empty or does not parse is an error
(`TaskFileUnreadableException`), never zero tasks: its area gets no Drake, and `DrakeExecutionService.CountTasksFromAllFiles`
lists it (and a missing file) in `ProjectTaskCount.Unreadable`, so the project does not finish and its error message
names the area.

Verification checks run in the project's code folder (`ProjectWorkspace.For`: an imported project's `SourcePath`, else
`workspace/`), and a step's `WorkingDirectory` is relative to it (TASK-179). `VerificationShell` runs every step under
bash — `/bin/bash`, or Git for Windows' bash on Windows — since steps are written in POSIX shell; only a Windows machine
without Git bash falls back to PowerShell.

### Reflection Configuration (NEW - 2026-03-15)

Controls Kobold self-reflection and escalation behavior:

```json
{
  "KoboldLair": {
    "Reflection": {
      "Enabled": true,
      "EscalationConfidenceThreshold": 30,
      "StallDetectionCount": 3,
      "MonitorIntervalSeconds": 45,
      "NoProgressTimeoutMinutes": 10,
      "MaxFileWriteRepetitions": 3
    }
  }
}
```

`Enabled`, `EscalationConfidenceThreshold` and `StallDetectionCount` reach each Kobold's `reflect` tool
(`Kobold.ReflectionConfig`, set by Drake, TASK-259), and the monitor reads its own.

- **EscalationConfidenceThreshold**: Confidence % below which `reflect` tool auto-escalates (default: 30)
- **StallDetectionCount**: Consecutive flat-progress reflections before auto-escalation (default: 3)
- **MonitorIntervalSeconds**: ReasoningMonitorService check interval (default: 45)
- **NoProgressTimeoutMinutes**: Minutes without step completion before monitor flags stall (default: 10)
- **MaxFileWriteRepetitions**: Repeated file writes before monitor flags stuck loop (default: 3)
- **SpendAware** (TASK-027, default off; also off with cost tracking off): `reflect` and the monitor read the task's real
  spend (`DrakeFactory.SpendReaderFor` → `Drake.SpendReader` → `Kobold.SpendReader`; Birko's `GetTaskSpendAsync`, the
  task's calls recorded with its id). It is measured by `CostTracking:Budget:TaskBudgetUsd` (Settings → Budgets; never
  enforced), else by what the project budget had left for the task (`TaskSpend`). `reflect`'s reply shows it, and spend
  80%+ of the budget at plan progress under half that share (`SpendPressure`) escalates NeedsSplit with that evidence,
  once per plan (`ReflectionTool.SpendEscalationRaised`: a later run of the same plan stays quiet, a reshape's new plan
  may raise it again); the monitor's "Budget concern" then uses the same rule instead of its reflection count. A split, a
  rewrite onto a fresh plan or another agent type starts the task's count again (`TaskRecord.SpendBaselineUsd`, set by
  `Drake.ResetSpendCountAsync`; its earlier spend still uses the project's budget), so a reshaped task does not come
  back already over

### Project Notifications (TASK-159)

One stream, seen three ways (FEATURE-026 D17): `ProjectNotificationService` keeps each project's notifications in its
`notifications.json`; Dragon gets the unread ones over `/dragon`, and the web header bell and the homepage's project
badges read the same records through `GET /api/v1/notifications` (owner-scoped, `?scope=all` for an admin, unread first)
and `POST /api/v1/notifications/{id}/read` (404 for a project the caller cannot see). Reading one stamps `ReadAt` rather
than deleting it, so the bell can list it as read; each project keeps its newest 50 read ones. A project's file is loaded
before a new notification is added, so a restart no longer saves over the unread ones. The bell polls every 15 s while
the page is visible, and refreshes at once when a decision card in the dock is answered or retired (TASK-160). `GET /api/v1/needs-you`
(TASK-147) gathers what waits on the caller across their projects — open decisions, failed and blocked tasks, unread
`feature_branch_ready` notifications — for the homepage's "Needs you" list and the header pill.

### Phone and tablet layouts (TASK-164)

The web client picks a layout by window width (`services/layout-mode.ts`).

- **Phone (below 900px):** a bottom tab bar (Projects, Board, Dragon, Notifications), drawn by the shell's footer on
  Birko's `Surface` model.
  - Board and Dragon follow the last project opened in the tab (`rememberProject`).
  - Dragon is `#/dragon` and the notifications `#/notifications`, both full screen.
  - The workspace keeps Board, Spec, Runs and Stats, read only: `b-kanban` is locked and there is no Retry. Git, Settings
    and API keys are not offered.
- **Tablet (900–1279px):** the desktop layout, with Dragon as an overlay over the page (`services/dock-overlay.ts`).
- **Desktop (1280px and wider):** Dragon docked.
- **Wide (1600px and wider, TASK-276):** still the desktop layout (`WIDE_MEDIA`). The pages drop Birko.Web.Shell's centred
  100rem column (`--b-content-max-width: none` on the shell), except reading pages (`#/settings`, `#/profile`,
  `#/notifications`, the shell's `reading-page` attribute), which keep it. Dragon rests at 30% of the workspace or
  home page, 360–1000px (the workspace computes it in px, as `b-split-panel` takes plain lengths only, and only while the
  person has not dragged a width of their own; a saved layout keeps only a dragged width). Capped settings panels centre.

Anything new that is desktop-only should check `layoutMode()` and re-render on `onLayoutModeChange`.

### Public previews (TASK-143, FEATURE-026 D23)

- **What it is:** a project's built static files (a workspace folder holding `index.html`), published at
  `https://<name>.<preview domain>/` for anyone with the link. Unlisted; the name is the project's slug plus 6 random
  characters, kept across republishes until Unpublish.
- **Hand-off:** `PreviewService` copies the folder to `KoboldLair:Previews:Path/<name>/`, through a staging folder
  swapped in. A separate static server serves it (TASK-248, at the godzilla release); KoboldLair serves none of it and
  runs no build.
- **What is copied:** regular files only. Links (symlinks, junctions) and anything whose name starts with a dot are
  skipped and listed. At most `MaxBytes` (100 MB) and `MaxFiles` (5,000), or nothing. A folder reached through a link
  anywhere below the workspace (or a workspace that is one) is refused (TASK-349).
- **Off** until `Previews:Path` and `Previews:Domain` are both set: 409 from REST, and the workspace says so.
- **Who and where:** the owner or an admin, by an explicit Publish:
  - REST: `GET`/`POST`/`DELETE /api/v1/projects/{id}/preview`, `POST .../preview/keep`;
  - Keeper's `preview` tool;
  - the workspace header's `kobold-preview-link` (the link only on a phone).
- **Taking it down:** Unpublish, or deleting the project (`ProjectService.Previews`). There is no expiry:
  `PreviewReminderJob` (hourly) raises one `preview_reminder` notification 30 days after a publish or Keep.
- **Stored:** `Project.Preview` (`PreviewJson` column).

### Workspace layouts (TASK-058)

Each person's own, across all their projects, keyed by their subject (`view_own`):

- **Server:** `GET`/`PUT /api/v1/layouts/current`, `GET /api/v1/layouts`, `PUT`/`DELETE /api/v1/layouts/{name}`, in
  `user_layouts` (`SqlLayoutRepository`). The layout is the client's JSON object, at most 16 KB; up to 50 named per
  person.
- **Client store:** `stores/layout-store.ts` reads the current layout once per page and saves changes after 400 ms.
  Its shape is Birko's `LayoutState` plus `openTab` and `dragonPinned`; the Dragon pin lives there (localStorage is the
  fallback).
- **Workspace:** a `b-split-panel` (collapses below 1280px). Its divider sets Dragon's width at rest, kept as Dragon's
  own width; focus or the pin still widen Dragon to ~60% (no divider meanwhile).
  - The tabs are `b-tabs reorderable`; the keyboard moves the open tab.
  - The Layouts menu saves, loads and deletes named layouts. A phone shows the saved tab order without reordering or
    the menu.
- **Divider (TASK-197, TASK-198):** since Birko.Web 0.5.3 the panel resizes its fixed-length column, so a drag moves
  Dragon's own width, and `split-resize` reports it as `detail` in rem (2 decimals).
  - `resized()` converts rem or px at the root font size (`toPx`) and still reads an older panel's `master` px. It
    keeps the panel's value as stored, and corrects in px only a width outside the minimums (a stored width a
    narrower window cannot fit).
  - The panel's `master-min="320px"` / `detail-min="280px"` stop the drag and the keys there, so nothing moves after
    a drop. A stored layout's width may be rem or px.
- **Animation:** the ~150 ms widening is b-split-panel's `--b-split-transition` (Birko.Web 0.5.3), which the workspace
  sets. A pointer drag is never animated, and reduced motion turns it off.

### Settings → Providers, Agents and API keys (TASK-161, TASK-192, TASK-162)

`#/settings` shows what `GET /api/v1/settings/capabilities` allows: admins (`manage_config`) get a Providers tab, a Birko
Shell `BaseListPage` over `/api/v1/providers`. Those routes exist only when a provider master key is set
(`KoboldLair:ProviderConfig:MasterKey` or `KOBOLDLAIR_MASTER_KEY`, providers kept in the database); without one the tab
says so. Edits go through `PUT /providers/{name}`, API keys are write-only (`PATCH /providers/{name}/key`, shown only
as Set/Missing), and Validate (`POST /providers/{name}/validate`) makes one short request through the provider.
**Choosing a provider and model** (TASK-383): `SetProviderForAgent` and `SetProviderForKoboldAgentType` take a name in any
case and store the configured one; no provider means the default one (for a Kobold type, the Kobolds'), with the model when
one is given. A model belongs to its provider: a Kobold type on another provider than the Kobolds' without a model uses that
provider's default model. `update_agent_config` keeps what is left out and clears what is null; a project's Wyvern model
counts without a provider, as its Wyrm's does.
**Provider records** (TASK-382): a name differing from another's only in case is refused (409), and a stored duplicate is
logged and ignored, the oldest staying. An edit without `configuration` (the form's) keeps the stored one and changes the
address (`endpoint` for `azureopenai`, else `baseUrl`) and `deployment`. A disabled provider gives way to the default one
wherever it is assigned, the assignment kept for when it is enabled again; the default cannot be disabled. Pass a model chosen
for a named provider to `GetProviderSettingsByName`, so it is dropped with that provider. The first import brings
`KoboldLair:DefaultProvider` along when it names an enabled provider.
The Providers tab's "Models" action edits a provider's model list; the Agents tab (TASK-192, `#/settings/agents`) sets
the default provider, each orchestrator's provider and model, and per-Kobold-type overrides
(`GET /providers/agent-types` lists the types an override can name). It reloads when opened, and lists a provider that
is assigned but not available as "<name> (not available)".
The Budgets tab (TASK-163, `#/settings/budgets`, admins) shows each budget beside today's, this month's or the top
project's spend and saves all four values (see Cost Tracking below).
The API keys tab (TASK-162, `#/settings/keys`) is for every signed-in user: `GET|POST /api/v1/keys`,
`POST /api/v1/keys/{id}/revoke` (mapped when `Authentication:OAuth:Enabled`). A key is a confidential client_credentials
OAuth client acting as `service:<name>` (names unique across every OAuth client, `/register`'s and older ones included, TASK-194), with view_own, manage_projects and execute_agents narrowed to its
creator's; its secret is returned once. Owners live in the `service_keys` table (`ServiceKeyRegistry`), as the OAuth
client store cannot be listed; `/register` records its admin as owner.
A key cannot create keys, revoking another person's takes `manage_users`, revoking one takes along keys it created, and a
key whose owner cannot be recorded is removed again; `/register` refuses a taken name (TASK-365).

### Provider keys at rest (TASK-130)

`ProviderKeyProtection` encrypts each stored provider API key with Birko's `FieldCipher`.
- **Format.** A versioned envelope, `bfc1:<key id>:…`, bound to the provider's name (case-insensitive) as associated
  data, so a key copied to another provider's row does not read.
- **Where the masters come from.** Birko's `ISecretProvider`, seeded from configuration:

```json
{ "KoboldLair": { "ProviderConfig": {
    "MasterKeyId": "k2", "MasterKey": "<base64, 32+ random bytes>",
    "PreviousMasterKeys": { "k1": "<the old master>" } } } }
```

- **From the environment** (TASK-367, `ProviderMasterKeys`). A master written `${ENV_VAR}` is that variable's value; with the
  variable unset the server refuses to start. The placeholder's text used to be the master itself: keys stored so are
  re-encrypted at the next start, with a warning to replace them.
- **Defaults.** `MasterKeyId` is `k1`. `MasterKey` falls back to `KOBOLDLAIR_MASTER_KEY`.
- **What a master can be.** A base64 string of 32 random bytes or more (`FieldCipher.GenerateMasterSecret`). Anything
  else is a passphrase: it is hashed with SHA-256 as before, and the server warns at startup.
- **At every start** the service re-encrypts every stored key not under the current key id:
  - keys in TASK-073's format (AES-GCM under SHA-256 of the master, no envelope), which still read meanwhile;
  - keys under a previous master.
  A key no configured master reads is logged and left as it is.

**Rotating the master:**
1. Generate a new master.
2. Set it as `MasterKey` under a new `MasterKeyId`, and move the old master under `PreviousMasterKeys` with its id.
3. Restart. The log says how many keys were re-encrypted.
4. Remove the previous master, and restart.

### Telemetry (TASK-124)

`DraCode.ServiceDefaults` traces and measures every Birko and DraCode source and meter by name (`Birko.*`,
`DraCode.*`), so their spans reach the Aspire dashboard with ServiceDefaults needing no Birko reference:
- **Stores.** Every store call is a `Birko.Data.Store` span named `{Entity}.{Operation}` (e.g.
  `DragonHistoryEntity.Read`, Birko TASK-1064), with duration, count and error metrics: `StoreRepository` wraps the
  factory's store with Birko.Telemetry's `WithAsyncBulkInstrumentation`.
- **LLM calls.** Every provider call is one `chat <model>` span of `Birko.AI` (Birko TASK-1063), carrying the GenAI
  tags (provider, model, input/output tokens, `error.type` and status Error on a failure). No prompt or response text
  is recorded.
- **Dragon replies.** Each reply is a `dragon reply` span (`DragonRequestQueue.Telemetry`, source
  `DraCode.KoboldLair.Dragon`) under the trace its request was made in (`DragonRequest.TraceParent`, taken when the
  request is created). The queue starts its workers with the execution context's flow suppressed, so no worker carries
  the trace of the connection that created the queue.

DraCode.Birko imports only Birko.Telemetry, the part with no ASP.NET Core (Birko TASK-1062), because the CLI shares it.

### Containers and CI (TASK-008)

- **Images.** `Dockerfile.koboldlair-server` and `Dockerfile.koboldlair-client`, each built from the DraCode checkout
  with Birko.Framework (and, for the client, Birko.Web) as named build contexts (`--build-context
  framework=../../Framework --build-context birko-web=../../Web`). The image rebuilds the developer layout under
  `/src/Birko`, so `$(BirkoSrc)` and the client's `build.js` resolve unchanged.
  - `.dockerignore` is an allowlist; `appsettings.local.json`, `.env` and build output never reach the builder.
  - **Server.** On the .NET SDK image, not the slim runtime, with Node 22 and Python 3: Kobolds and the verification
    step run `dotnet build`, `tsc` and `pytest` in the projects they generate. `python` is Python 3 (`python-is-python3`, TASK-271). `EXTRA_APT_PACKAGES` adds more tools.
    It runs as `app`, with `/data` as its volume: the projects, `koboldlair.db` and `HOME` (data-protection keys and
    the tool caches) all live there.
  - **Client.** On the ASP.NET runtime. `KoboldLair:ServerUrl` is the server as the *browser* reaches it (REST and
    `/wyvern` go there directly). `KoboldLair:ProxyServerUrl` (defaults to `ServerUrl`) is the server as the client
    host reaches it for its `/dragon` proxy (`http://server:8080` in compose).
- **Compose.** `docker-compose.yml` runs both: client on 57088, server on 57087, sign-in on, secrets from `.env`
  (`.env.example` lists them; compose refuses to start without the JWT secret, the master key and GitHub sign-in).
  `KOBOLDLAIR_SERVER_IMAGE` / `KOBOLDLAIR_CLIENT_IMAGE` run the published images instead.
- **Workflows, on demand only** (Actions → Run workflow; the user's rule, as in their other projects; no push or PR
  triggers). Both check out Birko.Framework and Birko.Web at `main` beside DraCode, so push the framework first.
  - `ci.yml`: build and all tests on windows-latest and ubuntu-latest.
  - `image.yml`: builds `ghcr.io/birko/koboldlair-server` / `-client` (choice: both, server, client), pushed as
    `:main` and `:<sha>` only from main, with the Birko revisions as labels; keeps the newest 40 versions.
- **Linux.** The suite passes on Linux. A specification path is matched with `\` as a separator everywhere
  (`SqlProjectRepository.NormalizeSpecPath`, `ProjectRepository.GetBySpecificationPath`). Since Birko TASK-1067, the
  file tools read a `/`-path as absolute when it lands in the workspace or an allowed path (or starts at a root folder
  the workspace lacks), else as workspace-relative.
- **godzilla.** Not yet: TASK-253 adds the stack.

### Graceful Shutdown (TASK-121)

```json
{ "KoboldLair": { "Shutdown": { "TimeoutSeconds": 30 } } }
```

Sets `HostOptions.ShutdownTimeout` (default 30 s), the whole budget for stopping. On Ctrl+C the host cancels each
background service's stopping token and waits: `DrakeExecutionService`'s runs take that token, so a Kobold saves its
plan and its run ends before the service stops. `ShutdownFlushService`, registered before the background services
(hosted services stop in reverse order), then saves Drakes' pending task files, the plans still in their
debounce (`KoboldPlanService.FlushAllAsync`, TASK-388; disposing the service writes nothing), the planning contexts and the
notifications. A pre-analysis or an analysis ends at the stop too (TASK-388): pass the stopping token to every model call it
makes; cancelled, it leaves the project's status alone, and it is made again after the restart. No lifetime callback blocks or sleeps.

### Daemon mode (TASK-047, FEATURE-020)

- **Commands.** `KoboldLair.Server --daemon` starts a detached server and returns once it is up. `--status` and
  `--stop` talk to it. None of the three runs a server of its own. Exit codes: 0 running, 1 stale state file,
  3 not running.
- **Home.** Each user's daemon lives in `~/.koboldlair` (`KOBOLDLAIR_HOME` overrides it), which is also its working
  directory:
  - `daemon.json` holds `pid`, `startedAt`, the bound `addresses`, `port`, a random per-start `token`, `ownerUser`,
    `serverVersion` (with the commit) and `shutdownTimeoutSeconds`. It is readable by its owner only: 0600 on Unix, an
    owner-only ACL on Windows (TASK-048).
  - The daemon listens on a free loopback port unless an address is configured (`urls` / `ASPNETCORE_URLS` /
    `--urls`, `http_ports`, `https_ports`, Kestrel endpoints).
  - `daemon.lock` is held with `FileShare.None`: one daemon per user.
  - `daemon.log` rolls at `KoboldLair:Daemon:LogMaxBytes` (10 MB) and keeps `LogRetainedFiles` (3) generations, through
    Birko.Logging.File. A failed write goes to `daemon.log.errors`.
- **Starting.** The spawner passes its own content root (`--contentRoot`). The daemon resolves a relative
  `ProjectsPath` and `user-settings.json` against it, so it reads exactly what a foreground run from that folder reads.
- **Stopping.** `--stop` sends SIGTERM on Unix and sets a named event per home on Windows. The host then stops
  gracefully (TASK-121): plans saved, task files flushed, then the state file and lock are removed. `--stop` kills the
  daemon only after its shutdown budget plus 15 s.
- **Process.** The detached server runs with `--daemon-run` (`DaemonHost`). Not meant to be typed.
- **Who gets in** (TASK-049, `DaemonTokenGate`):
  - A request carrying the daemon's token (`Authorization: Bearer`, or `?token=` for a socket) runs as its owner with
    every permission.
  - Without it, with JWT off, nothing gets in (401). With JWT on, the JWT rules decide.
  - A daemon ignores `Authentication:Daemon:LoopbackBypass`, which would let in every local user.
  - `--stop --force` kills a daemon that does not answer.
- **Clients** use `DraCode.KoboldLair.Discovery` (no other dependencies; `daemon.json`'s format lives there):
  - `LocalDaemon.TryFindLocalDaemonAsync` returns the running daemon, or null.
  - `SpawnLocalDaemonAsync` starts one and returns whichever answers; two clients at once land on one daemon.
  - `ConnectAsync(serverUrl, token, spawn)` uses a named server (`--server`) as it is, else finds or starts the local
    daemon.
  - The project is AOT-compatible: no reflection-based JSON.

### WebSocket Message Cap

`/dragon`, `/wyvern` and `/kobold` read whole messages up to a cap:

```json
{ "KoboldLair": { "WebSocket": { "MaxMessageBytes": 4194304 } } }
```

- Default 4 MiB; allowed 16 KiB – 16 MiB. A value outside that range stops the server at startup.
- A larger message closes the socket with `MessageTooBig` and is never parsed. The cap bounds the memory one connection
  can make the server hold for an incoming message.

### Rate Limiting Configuration (NEW - 2026-03-19)

Per-provider rate limiting to prevent API quota exhaustion:

```json
{
  "KoboldLair": {
    "RateLimiting": {
      "Enabled": false,
      "ProviderLimits": [
        { "Provider": "openai", "RequestsPerMinute": 60, "TokensPerMinute": 150000, "RequestsPerDay": 0, "TokensPerDay": 0 }
      ]
    }
  }
}
```

### Cost Tracking Configuration (NEW - 2026-03-19)

LLM usage tracking with per-call token recording, cost estimation, and budget enforcement:

```json
{
  "KoboldLair": {
    "CostTracking": {
      "Enabled": true,
      "Pricing": [
        { "Provider": "openai", "Model": "gpt-4o", "InputPricePerMillionTokens": 2.50, "OutputPricePerMillionTokens": 10.00 },
        { "Provider": "claude", "Model": "*", "InputPricePerMillionTokens": 3.00, "OutputPricePerMillionTokens": 15.00 }
      ],
      "Budget": {
        "DailyBudgetUsd": 50,
        "MonthlyBudgetUsd": 500,
        "ProjectBudgetUsd": 100,
        "WarningThresholdPercent": 80
      }
    }
  }
}
```

- **Token Usage Extraction**: All 10 providers now return `TokenUsage` (prompt + completion tokens) in `LlmResponse`
- **TrackedLlmProvider**: Decorator that wraps any provider with rate limiting + cost tracking. Usage records, pricing
  and rate limits key on the provider's configured name (`finstat`, `lan2`), not the client's "vLLM (model)": every
  config `ProviderConfigurationService` returns carries it under `ConfiguredNameKey`, and `KoboldLairAgentFactory` sets
  it as `ProviderName` (TASK-193). Name `RateLimiting.ProviderLimits[].Provider` and `CostTracking.Pricing[].Provider`
  by that name. Records made before that keep the old name
- **Budget Enforcement**: Blocks LLM calls when daily/monthly/project budgets are exceeded
- **Budgets set in Settings** (TASK-163): an admin's change (`GET`/`PUT /api/v1/budgets`, `manage_config`) is stored in
  `budget_settings` and wins over `Budget` here from then on. `BudgetSettingsService` writes it over the live budget
  object at startup and on each change, so enforcement uses it from the next call
- **Dragon Tool**: `view_cost_report` with actions: summary, daily, project, budget, rate_limits. `budget` lists each budget
  set in the live configuration with its own spend (TASK-399), never from `CheckBudgetAsync`, which names one only near its
  limit; `rate_limits` says when limiting is off. Add up token totals as `long`
- **REST** (TASK-046): `GET /api/v1/cost-report?period=daily|monthly` (UTC; the caller's own projects' usage by
  provider; an admin's report has every record, `byProject` and the budgets) and `GET /api/v1/agents/active[?scope=all]`
  (what runs per project, from `AgentStatusService`, the same data as Warden's `agent_status`)
- **Storage** (TASK-128): usage records live on Birko's `StoreUsageRepository` (`AiUsageRecords`) in the configured
  database (`ResilienceStores.UsageAsync`). Every total is a database aggregate: per provider, per project, per provider
  and project, a project's records. DraCode's old `usage_records` history was dropped at the person's choice, and every
  start drops it again if it reappears. The provider circuit breaker keeps its state in `AiCircuitBreakerStates`
  (`ResilienceStores.CircuitBreakerAsync`): loaded at startup and flushed at shutdown, so an open circuit stays open
  across a restart

### Allowed External Paths

Per-project access control for directories outside workspace:
- Managed via the `manage_external_paths` tool (Keeper), persisted through `IProjectRepository`
- Stored on the project row (`Project.Security.AllowedExternalPaths`, `SecurityJson` column) — the database is the only store for per-project agent settings
- Kobolds inherit project's allowed paths during execution
- What may be granted (TASK-122, `SqlProjectRepository.ResolveExternalPath`): a fully qualified path, stored resolved,
  never a filesystem root; a refusal is reported by the tool
- Birko's `PathHelper.IsPathSafe` checks every file operation against the workspace and the allowed paths (full paths,
  following symlinks since Birko TASK-1038/1039)
- `run_command` runs in the project's command sandbox (TASK-245, see Security Modes): a clean environment everywhere, and only the project's folders where bubblewrap runs

## Important Patterns

### Agent System Prompt Conventions

All agents in `DraCode.KoboldLair/Agents/` and `DraCode.Agent/Agents/` follow the same conventions inherited from `Birko.AI.Agent.cs`. Apply these when adding or editing any agent prompt; they are based on Anthropic's "Building Effective Agents" principles (simplicity, transparency, well-documented tools).

**Required interpolations** in the `SystemPrompt` getter (use `$@"..."` raw-interpolated strings):
- `{WorkingDirectory}` — if the agent uses file/shell tools, identify the sandboxed directory
- `{GetDepthGuidance()}` — virtual on `Agent`/`OrchestratorAgent`; tunes reasoning style based on `Options.ModelDepth` (1–10). Override the method, do NOT inline a `switch` in the prompt body
- `{GetFileOperationGuidelines()}` — include if the agent has any of `read_file` / `list_files` / `write_file` / `edit_file` / `append_to_file` / `search_code` tools
- `{GetCommonBestPractices()}` — include for agents that produce executable artifacts (code, tests); omit for pure-JSON analyzers or chat orchestrators where it doesn't apply

**Structure** (mirror `WyrmPreAnalysisAgent` as the exemplar):
1. One-line role statement with emoji and pipeline position
2. `{GetDepthGuidance()}` early (model sees reasoning style before content)
3. Process / responsibilities as a numbered list with a clear stop condition
4. Decision rules in priority order — be decisive, no "consider X then maybe Y"
5. Domain expertise as specific bullets (not "good at programming")
6. Closing instruction — what tool to call, or what format to emit

**Anti-patterns to avoid**:
- 🚫 Inline `Options.ModelDepth switch` in the prompt body — override `GetDepthGuidance()` instead
- 🚫 JSON output schemas inside `SystemPrompt` — put schemas in the user message (see `WyrmPreAnalysisAgent.AnalyzeSpecificationAsync`)
- 🚫 Tool descriptions duplicated in the prompt — tool docs live on the `Tool` class itself (Anthropic ACI principle)
- 🚫 Prompts over ~80 lines — attention dilutes; split into SystemPrompt (role + rules) + user message (data + format)
- 🚫 Plain `@"..."` when the prompt needs `{WorkingDirectory}` or any helper interpolation
- 🚫 Unreachable instructions like "test in different browsers" when the agent has no browser — write only steps the available tools can actually perform
- 🚫 A hand-typed list of agent types: render it with `AgentTypeValidator.PromptList()` / `PromptGroups` (TASK-304), the registry's types in the prompts' groups; how to choose among them is `AgentTypeGuide` (TASK-328), whose `Descriptions` must cover every registered type; `AgentTypePromptTests` fails when a prompt names a type the registry lacks or leaves one out

**Inheritance**:
- `OrchestratorAgent` for agents that route or coordinate (Dragon, Wyrm, Wyvern) — gets `GetOrchestratorGuidance()`, `ExtractTextFromContent()`, `ExtractJson()`
- `Agent` (direct) for specialist workers and council sub-agents (Sage, Sentinel, Seeker, Warden, Keeper, KoboldPlanner)
- `CodingAgent` / `MediaAgent` for language- or media-specialized agents (in `DraCode.Agent`)

Realignment audit was applied 2026-05-28 — see commit history for `DraCode.KoboldLair/Agents/`.

### Factory Pattern
- `AgentFactory.Create(provider, options, config, agentType)` - Creates specialized agents
- `AgentFactory` (in `Agents/`) - Creates Dragon, Wyrm, Drake agents with system prompts
- `KoboldFactory` (in `Factories/`) - Creates Kobolds with parallel limit enforcement
- `DrakeFactory` (in `Factories/`) - Creates and manages Drake supervisors
- `WyvernFactory` (in `Factories/`) - Creates Wyvern orchestrators
- `WyrmFactory` (in `Factories/`) - Creates Wyrm analyzers for specification processing
- **Scripted models in tests** (TASK-324): `KoboldLairAgentFactory.UseProviders((provider, agentType) => …)` hands a
  test's `ILlmProvider` in place of the one a provider name builds, for the calling async flow only (an `AsyncLocal`,
  restored on dispose; internal, nothing in configuration reaches it). It reaches every agent the factories build:
  Kobolds, the planner, the KoboldLair agents, `CreateLlmProvider`. `ScriptedModelSeamTests` uses it

### Configuration Layering
1. `appsettings.json` - Base config with all providers disabled
2. `appsettings.{Environment}.json` - Enables environment-specific providers
3. Environment variables - API keys and secrets
4. `projects.json` - Per-project configuration (agent settings, security, metadata)

### JSON Serialization
- Incoming: `PropertyNameCaseInsensitive = true` (accepts camelCase from JS)
- Outgoing: `PropertyNamingPolicy.CamelCase` (sends camelCase to JS)

### Stored times are moments
Every `DateTime` an entity stores is a UTC moment, declared `[UtcField]` (Birko.Data.SQL.Attributes), so it reads back
`DateTimeKind.Utc`; a plain one is a wall clock to Birko, read back `Unspecified`, and `ToUniversalTime` then shifts it
(TASK-235). `StoredTimesStayUtcTests` fails on a new one without it.

### Tools honour their cancellation token (TASK-079)
Every agent tool's `ExecuteAsync` takes a `CancellationToken`.
- Pass it to every awaited call that accepts one, and check it at the top of a loop that does real work.
- Never let a broad `catch` turn a cancellation into an "Error: …" reply: rethrow `OperationCanceledException` when the
  token is cancelled.
- A tool with nothing cancellable says so in a one-line comment at the top of `ExecuteAsync`.
- Two deliberate exceptions:
  - A person's file being written (`specification.md`) is written whole, not cancelled halfway.
  - Bookkeeping after a state change is recorded is not cut short.
- The council delegation carries the run's token to the member's run (`delegate_to_council` → `DelegateToCouncilAsync` →
  `ProcessTaskAsync`). A Dragon reply itself is started without one (TASK-187).

### Stored enums keep their numbers
An enum stored as a number (`TaskStatus` in the tasks table and the tracker JSON, the `PendingDecision` enums, the
framework's plan and escalation enums) has explicit values. Append new members with the next number; never renumber
or reorder.

## Testing

**Verification is an attribute of the feature/task being built — not a separate parallel tree.** Don't grow a stand-alone, module-indexed test-checklist tree disconnected from `docs/features/` and `tasks/`; that's a third axis that drifts. Instead:

- **Automated tests live in `tests/`** (`DraCode.KoboldLair.Tests` + any E2E) — runnable, version-controlled, the single source of "proof it works".
- **Layer automated coverage** (esp. for the web client), cheapest-first:
  1. **Generated smoke** — sweep every route/screen for "renders + no console errors + no failed requests", deriving the route list from the app's own manifest/router so it's **self-maintaining**.
  2. **Authored happy-path flows** — a few hand-written E2E flows for the important entities, reusing shared page objects.
  3. **Manual judgement** — only what a human must eye (copy, layout/feel). Keep these as a **coverage ledger** (each item tagged `[auto → spec]` / `[manual]`) or the task's `## Human test plan` — co-located with `tests/` or the task, not a free-floating doc tree.
- **Acceptance criteria belong on the feature** (`docs/features/FEATURE-NNN/`) and the task's Human test plan.
- **Done-gate:** done only when **automated tests pass *and* manual/acceptance checks were actually run** ("automated tests passing ≠ the feature works"). The generated smoke is the floor, not the ceiling.
- **Test data isolation** — run E2E against a **local / throwaway KoboldLair host**, never a shared or hosted one. The current smoke is read-only (`requireAuth:false`), but it still hits the host on mount, and once you wire authenticated/CRUD routes (see `tests/ui-e2e/README.md`) the specs mutate real data — point them at a disposable backend + a dedicated test account, never dev/prod. See the package README's *Test data isolation* section.

## Project Generation Guidelines

### Documentation Timing
- **README.md and similar project description files should be created LAST**, after all code is complete
- This ensures documentation accurately reflects the final project structure
- Wyvern/Kobolds should prioritize code implementation tasks before documentation tasks
- Documentation tasks should have **Low** priority to naturally execute last

## Documentation Index

- `docs/README.md` - Documentation overview
- `docs/specs/` - What each capability does today, harvested from the code (`/specs`); `.map.yml` maps areas to sources. Regenerate, never hand-edit
- `docs/architecture/` - Architecture and technical specifications
- `docs/setup-guides/` - Provider and feature setup guides
- `docs/troubleshooting/` - Troubleshooting guides
- `docs/Dragon-Requirements-Agent.md` - Dragon agent details
- `docs/Wyvern-Project-Analyzer.md` - Wyvern project analyzer details
- `docs/Drake-Monitoring-System.md` - Drake supervisor details
- `docs/Kobold-System.md` - Kobold worker details

## Testing

```bash
# Build and verify
dotnet build ./DraCode.slnx

# Run with Aspire dashboard for monitoring
dotnet run --project DraCode.AppHost
# Dashboard opens at https://localhost:17094
```

## Common Issues

1. **Provider not loading**: Check `ASPNETCORE_ENVIRONMENT` matches your config file
2. **API key not found**: Set environment variable for provider type (e.g., `ANTHROPIC_API_KEY`)
3. **WebSocket auth failed**: Verify token in query string matches server config
4. **Kobold limit reached**: Check `agents.kobold.maxParallel` in `projects.json`
5. **Network errors marking tasks as complete**: Fixed in v2.5.1 - update to latest version

## Error Handling

### LLM Provider Errors
- **Network Errors**: Retry logic with exponential backoff (default: 3 retries)
  - After retries exhausted, error is properly propagated to task status
  - Tasks marked as "Failed" instead of "Done" (fixed in v2.5.1)
- **Rate Limiting (429)**: Respects `Retry-After` header
- **Server Errors (5xx)**: Automatic retry with backoff
- **Configuration Errors**: Immediate failure with clear error message
- All providers use `SendWithRetryAsync` in `LlmProviderBase`

## Known Issues & Architectural Debt (2026-03-15)

28 execution pipeline gaps were fixed in commit `402dbc1`. 12 remaining items — all **resolved as of 2026-03-16** (see `git log` of the former `TODO.md`). Verified against current code 2026-05-28. The descriptions below capture the *original* issue shape; each line ends with how it was resolved.

### Concurrency Issues — resolved
- **Blocking sync-over-async** → Fully resolved as of TASK-018 (2026-05-29): `Tool` base class is `ExecuteAsync`-only (sync `Execute` removed; `ExecuteAsync` promoted to `abstract` in `Birko.AI.Contracts\Tools\Tool.cs`); all 23 DraCode tools + 9 Birko.AI tools migrated to async-only; `Kobold.cs:1344` second caller migrated to `await tool.ExecuteAsync(...)`; `AskUserTool`'s internal `Task.WhenAny+GetAwaiter().GetResult()` rewritten as proper `await`; DragonService callbacks remain `Func<..., Task>`. Zero `.GetAwaiter().GetResult()` in either DragonService or `Agents/Tools/` (DraCode or Birko.AI).
- **Git lock contention** → Birko's `GitService` (TASK-132) holds a lock per repository for each operation, process-wide; its commands run through `ProcessRunner` (both pipes drained, a timeout, cancellation), which removed the old pipe deadlock.

### Data Persistence Issues — resolved by Birko.Data.SQL migration
- **Plan save debounce race** → `SqlPlanRepository` writes immediately on every `SavePlanAsync`; file debounce kept only for human-readable output. (Drakes did not use it until TASK-267, which also fixed the save queue.)
- **Dragon history race** → `SqlHistoryRepository` with `SemaphoreSlim`-serialized writes.
- **Escalation persistence gap** → `ReflectionTool` now awaits `SavePlanAsync` (immediate, not debounced) before invoking the escalation callback.
- **Circuit breaker state lost** → resolved by TASK-128: the breaker keeps its state in the database through Birko.AI.Resilience.Data's store.

### Git/Worktree Issues — resolved
- **Stale worktrees on restart** → `ProjectGit.TryPruneWorktreesAsync` (Birko's `PruneWorktreesAsync`) invoked from `Program.cs` startup, iterates all projects.
- **Commit failure silent** → `CommitFailed` bool added to `TaskRecord` / `TaskEntity` / `TaskViewModel` / `EntityMapper`; Drake sets it on commit failure.

### Client-Side Issues — resolved
- **Event listener leak** → moot in the new UI: dragon-view rewritten as a Shadow DOM `BaseComponent` (from `birko-web-core`), which handles connectedCallback/disconnectedCallback lifecycle automatically. Old vanilla-JS `dragon-view.js` (now in `wwwroot/archive/old-vanilla-ui/`) had the explicit `_handlers` / `detachEventListeners` fix.
- **Notification dedup** → resolved then by a `seenIds` Set in the old client store; that store was replaced in TASK-159 by the header bell's, which reads the server's list (`GET /api/v1/notifications`), so there is nothing to dedupe.

### Birko.Framework Migration Impact

The Birko.Data.SQL migration (PostgreSQL) resolved 4 of the 12 remaining issues by replacing file-based JSON storage with transactional database writes. Mapping:

| Birko Module | Resolves | Issues |
|--------------|----------|--------|
| `Birko.Data.SQL` (PostgreSQL) | Plan save race, history race, escalation persistence, circuit breaker state | 4 of 12 |
| `Birko.BackgroundJobs` | Partial help with worktree cleanup (startup job) | 1 of 12 |
| `Birko.Caching.Redis` / `Birko.EventBus` | Partial help with cross-branch API visibility, notification dedup | 2 of 12 |
| *Not applicable* | Tool async interface, git mutex, DragonService callbacks, event listener leak, commit failure propagation | 5 of 12 |
