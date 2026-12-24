---
area: task-scheduling-and-state
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Services/DrakeExecutionService.cs
  - DraCode.KoboldLair.Server/Services/DrakeMonitoringService.cs
  - DraCode.KoboldLair.Server/Services/PeriodicBackgroundService.cs
  - DraCode.KoboldLair.Server/Services/ProjectWork.cs
  - DraCode.KoboldLair/Agents/Tools/BatchTaskTool.cs
  - DraCode.KoboldLair/Agents/Tools/CancelTaskTool.cs
  - DraCode.KoboldLair/Agents/Tools/SetTaskPriorityTool.cs
  - DraCode.KoboldLair/Events/FeatureBranchReadyEvent.cs
  - DraCode.KoboldLair/Events/Handlers/KoboldLifecycleHandler.cs
  - DraCode.KoboldLair/Events/Handlers/TaskStatusChangedHandler.cs
  - DraCode.KoboldLair/Events/KoboldLifecycleEvent.cs
  - DraCode.KoboldLair/Events/ProjectStatusChangedEvent.cs
  - DraCode.KoboldLair/Events/TaskStatusChangedEvent.cs
  - DraCode.KoboldLair/Factories/AgentLimitResolver.cs
  - DraCode.KoboldLair/Factories/DrakeFactory.cs
  - DraCode.KoboldLair/MessageQueue/QueueTaskDispatcher.cs
  - DraCode.KoboldLair/MessageQueue/TaskCompletionHandler.cs
  - DraCode.KoboldLair/Messages/KoboldHeartbeatMessage.cs
  - DraCode.KoboldLair/Messages/TaskCompletionMessage.cs
  - DraCode.KoboldLair/Models/Agents/DrakeStatistics.cs
  - DraCode.KoboldLair/Models/Configuration/MessagingConfiguration.cs
  - DraCode.KoboldLair/Models/Tasks/TaskFileUnreadableException.cs
  - DraCode.KoboldLair/Models/Tasks/TaskLifecycle.cs
  - DraCode.KoboldLair/Models/Tasks/TaskPriority.cs
  - DraCode.KoboldLair/Models/Tasks/TaskPriorityChange.cs
  - DraCode.KoboldLair/Models/Tasks/TaskRecord.cs
  - DraCode.KoboldLair/Models/Tasks/TaskRetryOutcome.cs
  - DraCode.KoboldLair/Models/Tasks/TaskStatus.cs
  - DraCode.KoboldLair/Models/Tasks/TaskTags.cs
  - DraCode.KoboldLair/Models/Tasks/TaskTracker.cs
  - DraCode.KoboldLair/Orchestrators/Drake.cs
  - DraCode.KoboldLair/Orchestrators/ReadyTaskScheduler.cs
  - DraCode.KoboldLair/Orchestrators/TaskStateStore.cs
  - DraCode.KoboldLair/Services/AtomicText.cs
  - DraCode.KoboldLair/Services/TaskStateWal.cs
shaped-by: [FEATURE-017, FEATURE-026, FEATURE-027, FEATURE-028, FEATURE-029, FEATURE-031, FEATURE-032, FEATURE-033, FEATURE-034, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Task scheduling and state (Drake)

## Purpose

Once a project has been analysed into areas of tasks, this capability decides which tasks run, in what order and how many at once, watches the work, and keeps each task's state safe across crashes and restarts. One supervisor, called a Drake, looks after each area's task file and gives ready tasks to worker agents, called Kobolds. Every later step of the pipeline (planning, execution, the verify gate, failure recovery, project verification) and every task view depends on the states it keeps.

## Requirements

### Requirement: Projects picked up for execution

The system SHALL look for work every 30 seconds and process only projects whose status is Analyzed or InProgress, whose execution state is Running, and whose Drake agent is enabled.

#### Scenario: Analysed project starts

- **Given** a project that is Analyzed and Running with its Drake enabled, and a task file with work to do
- **When** the next execution cycle runs
- **Then** a Drake is created for the area and the project's status becomes InProgress

#### Scenario: Paused project is left alone

- **Given** an InProgress project whose execution state is Paused, Suspended or Cancelled
- **When** an execution cycle runs
- **Then** none of its tasks is started

### Requirement: Areas work independently

The system SHALL start each area's work without waiting for it, and SHALL NOT start an area again while its earlier work is still going, so a long task holds up neither another area nor another project.

#### Scenario: Long run in one area

- **Given** a project whose `backend` area is still running a task from an earlier cycle and whose `frontend` area has a ready task
- **When** the next cycle runs and the project's limits allow it
- **Then** the `frontend` task starts, and `backend` is not entered a second time

### Requirement: Server-wide limit on areas at work

The system SHALL work on at most 5 areas at the same time across all projects; further areas wait for one of them to finish.

#### Scenario: Sixth area waits

- **Given** 5 areas with work in progress
- **When** a cycle starts a sixth area's work
- **Then** that area begins only when one of the 5 has ended

### Requirement: Drake work slots per project

The system SHALL let at most the project's Drake limit of areas start tasks at once. The limit is the project's stored `drake` parallel limit (1 unless changed), or `KoboldLair:Limits:MaxParallelDrakes` when the project is not known. An area with nothing running and nothing ready frees its slot.

#### Scenario: Second area waits for a slot

- **Given** a project with a Drake limit of 1 and one area running a task
- **When** another area has a ready task
- **Then** that task stays Unassigned until the first area frees the slot

#### Scenario: Waiting area holds no slot

- **Given** an area whose only open task has failed and awaits a retry
- **When** a cycle processes it
- **Then** its Drake stays alive but its slot is free for another area

### Requirement: Kobold limit defers a task

The system SHALL leave a ready task unstarted when the project already has as many Kobolds assigned or working as its stored Kobold limit allows (`KoboldLair:Limits:MaxParallelKobolds` when the project is not known), and try it again in a later cycle.

#### Scenario: Limit reached

- **Given** a project with a Kobold limit of 1 and one Kobold working
- **When** the scheduler tries to start another ready task
- **Then** no Kobold is created, the task stays Unassigned and is not marked failed

### Requirement: When an area gets a Drake

The system SHALL create a Drake for an area only when its task file exists, not every task in it is done or cancelled, and it has something to do: a ready task, or a task that is assigned, running, failed, or waiting on a person.

#### Scenario: Finished area

- **Given** an area whose tasks are all Done or Cancelled
- **When** a cycle runs and the area has no Drake
- **Then** no Drake is created for it

#### Scenario: Only failed tasks

- **Given** an area with a failed task and other tasks waiting on it
- **When** a cycle runs
- **Then** the area gets or keeps its Drake, so recovery can retry the failed task

### Requirement: Idle areas are unloaded

The system SHALL save and remove an area's Drake when it has unassigned tasks, none of them ready, and no task that is assigned, running, failed or waiting on a person. The Drake is created again when an unassigned task becomes ready.

#### Scenario: Area waiting on another area

- **Given** an area whose tasks are all Unassigned and depend on unfinished tasks of another area
- **When** a cycle processes it
- **Then** its Drake is removed, and it is created again once such a dependency is Done

### Requirement: Dependencies must be done first

The system SHALL start a task only when every dependency is Done, in its own area or any other area of the project. Dependencies come from the task's stored list, or from a `(depends on: a, b)` clause in its text when that list is empty.

#### Scenario: Cross-area dependency

- **Given** a frontend task depending on `api-1`, and `[api-1]` in the backend area is Working
- **When** ready tasks are chosen
- **Then** the frontend task is not started until `[api-1]` is Done

#### Scenario: Cancelled dependency

- **Given** a task depending on a task that is Cancelled
- **When** ready tasks are chosen
- **Then** the dependent task keeps waiting, since only Done satisfies a dependency

### Requirement: A dependency names a task by its leading tag

The system SHALL match a dependency only to the task whose text starts with that name in square brackets, ignoring letter case. The same tag quoted later in another task's text does not count.

#### Scenario: Tag quoted elsewhere

- **Given** a Done task whose text mentions `[api-1]` in the middle, and the real `[api-1]` task still Unassigned
- **When** a task depending on `api-1` is checked
- **Then** the dependency is unmet

### Requirement: Failed dependencies block a task

The system SHALL mark an unassigned task BlockedByFailure when any of its dependencies has failed, and return it to Unassigned when a check finds that none of them is failed any more.

#### Scenario: Blocked, then released

- **Given** a task depending on a failed task in the same area
- **When** the failed task is retried and the area is checked again
- **Then** the blocked task goes from BlockedByFailure to Unassigned and starts once the dependency is Done

#### Scenario: Independent task still runs

- **Given** an area with a failed task and a ready task that does not depend on it
- **When** a cycle runs
- **Then** the ready task is started

### Requirement: Order of ready tasks

The system SHALL order an area's ready tasks by priority (Critical, High, Normal, Low); within a priority, tasks that fix a failed task first, the fix that most tasks wait on ahead of the others; and then the simplest first, estimated from words in the task text.

#### Scenario: Priority wins

- **Given** a ready Low task and a ready High task in one area
- **When** the tasks are ordered
- **Then** the High task comes first

#### Scenario: Fix task before ordinary work

- **Given** a fix task and an ordinary task, both Normal and ready
- **When** the tasks are ordered
- **Then** the fix task comes first

#### Scenario: Word-based complexity

- **Given** two ordinary Normal tasks, "Create the login page" and "Integrate the payment service"
- **When** the tasks are ordered
- **Then** the "Create" task comes first ("setup", "create" and "add" rate simplest; "integrate", "refactor" and "optimize" rate hardest)

### Requirement: Changing a task's priority

The system SHALL set a task's priority to critical, high, normal or low on request, save it in the task file and the task store, and use it the next time ready tasks are ordered. A Done task's priority is left as it is.

#### Scenario: Priority raised

- **Given** an Unassigned Normal task
- **When** `set_task_priority` is called with its full id and `critical`
- **Then** the task is Critical in its task file and the reply gives the old and new priority

#### Scenario: Done task refused

- **Given** a Done task
- **When** its priority is changed
- **Then** nothing changes and the reply says the task is already completed

#### Scenario: Unknown priority

- **Given** any task
- **When** `set_task_priority` is called with `urgent`
- **Then** the reply is an error listing critical, high, normal and low

### Requirement: Cancelling a task

The system SHALL cancel a task on request: any run of it is stopped and can no longer change its state, it is not picked up again by the scheduler, and its message becomes "Cancelled", followed by the reason when one is given.

#### Scenario: Running task cancelled

- **Given** a Working task
- **When** it is cancelled with the reason "not needed"
- **Then** its Kobold is stopped, its status is Cancelled and its message is "Cancelled: not needed"

#### Scenario: Not cancellable

- **Given** a task that is Done, already Cancelled, or waiting on a person's decision
- **When** a cancel is requested
- **Then** it is refused with the task's current state and nothing changes

### Requirement: Naming a task to cancel in chat

The system SHALL let `cancel_task` name a task by its id, by at least the first 8 characters of its id, or by its tag, and only in projects visible to the user. A reference matching several tasks is refused.

#### Scenario: Ambiguous reference

- **Given** two tasks in a project that both start with `[api-1]`
- **When** `cancel_task` is called with `api-1`
- **Then** nothing is cancelled and the reply asks for the full id

#### Scenario: Someone else's project

- **Given** a project the user cannot see
- **When** `cancel_task` names it
- **Then** the reply is that the project was not found

### Requirement: Retrying a failed task

The system SHALL return a failed task to Unassigned on request and clear its error, whether or not its area has a live Drake. A task that is not Failed is left alone.

#### Scenario: Retry with no Drake loaded

- **Given** a Failed task whose area has no live Drake
- **When** it is retried
- **Then** the task file and the task store both show it Unassigned with no error

#### Scenario: Not failed

- **Given** a Working task
- **When** a retry is requested
- **Then** nothing changes and the caller is told it is not failed

### Requirement: Retry reopens a finished project

The system SHALL set a project that is AwaitingVerification, Verified, Completed or Failed back to InProgress when one of its failed tasks is retried, and report the status it was reopened from.

#### Scenario: Retry after the project failed

- **Given** a project with status Failed and a Failed task
- **When** the task is retried
- **Then** the project becomes InProgress and the result says it was reopened from Failed

### Requirement: Blocked and reassigned tasks in bulk

The system SHALL offer `batch_task_operations` to list blocked tasks, return a project's blocked tasks to Unassigned (the project given by its id), and give a task another agent type and set it back to Unassigned. An unknown agent type becomes `coding`. A Done task, or one waiting on a decision, is not reassigned.

#### Scenario: Reassign a failed task

- **Given** a Failed task of agent type `coding`
- **When** `reassign` is called with its id and `csharp`
- **Then** the task is Unassigned with agent type `csharp`

#### Scenario: Reset while the dependency is still failed

- **Given** a blocked task whose dependency is still Failed
- **When** `reset_blocked` is run and the area is checked again
- **Then** the task becomes BlockedByFailure again

### Requirement: Task states shown to people

The system SHALL name each stored status in six words: to do (Unassigned, BlockedByFailure), in progress (NotInitialized, Working, AwaitingHumanDecision), verify (Verify), done, failed and cancelled. Blocked is a separate flag with a reason.

#### Scenario: Waiting on an answer

- **Given** a task with status AwaitingHumanDecision
- **When** its state is shown
- **Then** it reads "in progress" and blocked, with the reason "waiting on your answer"

#### Scenario: Waiting on a cancelled task

- **Given** an Unassigned task depending on `api-1`, which is Cancelled in the task list it is judged against
- **When** its state is shown
- **Then** it reads "to do" and blocked, with the reason "waits on cancelled task api-1"

### Requirement: Task files

The system SHALL keep each area's tasks in `{area}-tasks.json`, which it reads back, with a readable `{area}-tasks.md` beside it. The Markdown is read only when there is no JSON file. It holds a table of tasks, agents and states, a summary count and a list of errors.

#### Scenario: Both files present

- **Given** an area whose Markdown was edited by hand and whose JSON was not
- **When** the area is loaded
- **Then** the JSON's tasks are used and the Markdown edit is ignored

#### Scenario: State cell

- **Given** a Working task
- **When** the Markdown is written
- **Then** its state cell reads "in progress · working" after a coloured marker

### Requirement: Task files are written whole

The system SHALL write a task file to a temporary file and swap it in, so a process killed during a save leaves either the old file or the new one complete.

#### Scenario: Killed during a save

- **Given** an area with a saved task file
- **When** the server is killed while writing a new version
- **Then** the file on disk is still the complete earlier version, or the complete new one

### Requirement: Unreadable task file is never an empty area

The system SHALL treat a task JSON file that is empty or does not parse as an error, not as an area with no tasks: its area is not worked on, and an attempt to count the project's tasks records on the project which areas cannot be read.

#### Scenario: Broken JSON

- **Given** a project whose `backend-tasks.json` is empty and whose other areas are done
- **When** a cycle checks the project
- **Then** the project does not finish and its error message begins "Task files cannot be read, so the project cannot finish:" and names `backend`

### Requirement: No empty save over existing tasks

The system SHALL refuse to save an empty task list over a task file that holds tasks.

#### Scenario: Nothing was loaded

- **Given** a Drake that holds no tasks and a task file on disk that holds some
- **When** the Drake saves
- **Then** the file is left as it is and a warning is logged

### Requirement: Saves are grouped

The system SHALL group routine task changes into one save about 2 seconds after the first, and save at once when a task is synced as Done or Failed, cancelled, retried or given a new priority. A save still waiting is written before the task file is read back.

#### Scenario: Several quick changes

- **Given** three routine status changes within one second
- **When** 2 seconds have passed since the first
- **Then** the task file is written once with all three

### Requirement: Finished states survive a crash

The system SHALL log status changes from a run's end, a cancel or a wait on a person in `{area}-tasks.wal` before applying them, and replay that log when the area's Drake is next created. A successful save clears the entries it holds and keeps later ones.

#### Scenario: Crash before the save

- **Given** a task whose failure is in the log but not yet in the task file when the server is killed
- **When** the server restarts and creates the area's Drake
- **Then** the task is Failed with its error

#### Scenario: Damaged log line

- **Given** a log whose last line was cut off
- **When** it is replayed
- **Then** that line is skipped and the others are applied

### Requirement: Done without its commit runs again

The system SHALL, when replaying the log, keep a task Done if its commit was recorded or the project has no git repository, and otherwise mark it Failed so that it can be retried.

#### Scenario: Crash between Done and the commit

- **Given** a git project whose log says a task is Done and records no commit
- **When** the log is replayed after a crash
- **Then** the task is Failed with a message saying no commit was recorded

#### Scenario: Commit landed

- **Given** the same log with the commit's id recorded for the task
- **When** it is replayed
- **Then** the task is Done and carries that commit id

### Requirement: Unfinished tasks are recovered

The system SHALL recover a task marked assigned or running that no Kobold is working on, for example after a restart. If its plan is complete the task goes through the normal finishing steps; otherwise it returns to Unassigned and counts one automatic attempt.

#### Scenario: Restart during a run

- **Given** a Working task with an unfinished plan when the server stopped
- **When** the area is next processed after the restart
- **Then** the task is Unassigned and can run again

#### Scenario: Plan was complete

- **Given** a Working task with no Kobold and a completed plan
- **When** the area is processed
- **Then** its verification steps, acceptance check (when on) and commit run, rather than the work being redone

### Requirement: Recovery reruns are bounded

The system SHALL rerun an unfinished task on its own only while its automatic attempts are below the limit (8 by default). At the limit the task goes to a person on a decision card, or fails permanently when no card can be raised.

#### Scenario: Attempts used up

- **Given** an unfinished task with 8 automatic attempts and a working decision store
- **When** recovery would run it again
- **Then** the task waits on a person's decision instead of returning to Unassigned

### Requirement: Monitoring

The system SHALL check every live Drake each `KoboldLair:Limits:MonitoringIntervalSeconds` (60 by default), at most 5 at once: bring task states in line with their Kobolds, expire overdue decisions, handle stuck Kobolds, let finished ones go and save the task file.

#### Scenario: Live run ends

- **Given** a run still registered as live whose Kobold has just reported Done
- **When** monitoring runs at that moment
- **Then** monitoring leaves the task for the run itself to finish

### Requirement: Stuck Kobolds are stopped

The system SHALL stop a working Kobold that has had no model response for longer than the timeout, fail its task and save its plan's progress. The timeout is the project's Kobold timeout in seconds when above 0, else `KoboldLair:Limits:StuckKoboldTimeoutMinutes` (60 in the shipped settings, 30 when unset).

#### Scenario: Model call hangs

- **Given** a project with a Kobold timeout of 1800 seconds and a Kobold silent for 31 minutes
- **When** monitoring runs
- **Then** its run is cancelled, its task becomes Failed, and its completed steps stay in the saved plan

#### Scenario: Another project's Kobold

- **Given** a second project with a longer timeout and a Kobold silent for the same 31 minutes
- **When** the first project's Drake is checked
- **Then** the second project's Kobold is not touched

### Requirement: Failed planning fails the task

The system SHALL fail a task, without running it, when its planner produces no plan, with an error beginning "Planning failed:". Any other error while planning lets the task run without a plan.

#### Scenario: Planner's model call fails

- **Given** planning is enabled and the planner's model call fails
- **When** the task is started
- **Then** the task becomes Failed with "Planning failed:" and the reason, and no work is done on it

### Requirement: Dependency context for a task

The system SHALL tell a Kobold, for each Done dependency in any area, which agent did it, its commit and up to 20 of its files, and its handoff note when it has one. It adds the interface notes of those tasks' own dependencies. Once this context reaches 12,000 characters, no further note is added.

#### Scenario: Frontend task after a backend task

- **Given** a frontend task depending on a Done backend task that left a handoff note
- **When** its Kobold is created
- **Then** the Kobold's context holds that note under "Completed Dependencies"

### Requirement: Project completion

The system SHALL move a project to AwaitingVerification and raise a `project_complete` notification when no area is at work, every task file was read, and every task in all areas is Done or Cancelled.

#### Scenario: Last task done

- **Given** a project with 9 Done tasks and 1 Cancelled task, and no area at work
- **When** its completion is checked
- **Then** its status becomes AwaitingVerification and the notification is raised

#### Scenario: Another area still open

- **Given** a project whose `backend` area is done and whose `frontend` area has an Unassigned task and no Drake
- **When** its completion is checked
- **Then** the project stays InProgress

### Requirement: Shutdown keeps running work

The system SHALL, on a graceful stop, start no new cycle, signal running tasks to stop and wait for them within the server's shutdown budget. A stopped task with an unfinished plan is not marked failed.

#### Scenario: Server stopped during a run

- **Given** a Kobold partway through a plan
- **When** the server is stopped gracefully
- **Then** the run ends with its task still in progress, and the task resumes after the restart

### Requirement: Task store holds a copy

The system SHALL write each task change to the task store in the order the changes were made, add store rows for tasks found only in a task file when a Drake is created, and keep working from the task file when a store write fails.

#### Scenario: Store write fails

- **Given** a live Drake and a store that rejects one update
- **When** a task changes state
- **Then** the failure is logged with the task's id, the task file holds the change, and later updates are still written

### Requirement: Resetting a project's Drakes

The system SHALL, when all of a project's Drakes are removed for a reset, drop their unsaved changes and refuse any later write by them, so they cannot overwrite the new task files.

#### Scenario: Reset while a save is waiting

- **Given** a Drake with a grouped save still waiting
- **When** the project's Drakes are all removed
- **Then** that save is not written

### Requirement: Task events

The system SHALL publish an event when a Kobold starts, completes, fails or times out, and when a run's end or a cancel changes a task's status; each one is written to the server log.

#### Scenario: Task fails

- **Given** a Working task
- **When** its Kobold fails
- **Then** the log shows the change from Working to Failed with the project, the task and the error
