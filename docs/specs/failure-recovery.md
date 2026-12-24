---
area: failure-recovery
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Jobs/FailureRecoveryJob.cs
  - DraCode.KoboldLair/Agents/Tools/RetryFailedTaskTool.cs
  - DraCode.KoboldLair/Models/Tasks/TaskRetryOutcome.cs
  - DraCode.KoboldLair/Orchestrators/AcceptanceGate.cs
  - DraCode.KoboldLair/Services/ErrorClassifier.cs
shaped-by: [FEATURE-026, FEATURE-031, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Failure recovery

## Purpose

When a task fails, this capability decides what happens next: whether it is retried on its own, when, how often, and what is done once retrying stops. It sorts failures into those worth repeating and those that are not, holds back retries while a model provider is failing, turns a lasting failure into a tracked fix task, and lets a person retry failed tasks from chat. It also handles finished work that its checks refuse: sent back, handed to a person, or failed. Task execution, the verify gate and anyone running a project unattended depend on it.

## Requirements

### Requirement: Recovery runs every five minutes

The system SHALL look for failed tasks to recover every 5 minutes, the first time 5 minutes after the server starts its recurring jobs.

#### Scenario: Failed task waits for the cycle

- **Given** a task that failed with a transient error and is already due for a retry
- **When** the next 5-minute recovery cycle runs
- **Then** the task goes back to Unassigned

### Requirement: Which projects are recovered

The system SHALL recover tasks only in projects whose status is InProgress and whose execution state is Running, and only in areas that have a live supervisor (Drake).

#### Scenario: Paused project

- **Given** an InProgress project that is Paused and holds a failed task due for a retry
- **When** a recovery cycle runs
- **Then** the task stays Failed

#### Scenario: One project's error does not stop the cycle

- **Given** two projects to recover, where processing the first one throws an error
- **When** a recovery cycle runs
- **Then** the error is logged and the second project is still processed

### Requirement: Failed model calls are judged by the provider's answer

The system SHALL store a failed task's error category from the model provider's own classification when a model call failed: a rate limit, a server error, a timeout or a network failure is transient; every other kind is permanent.

#### Scenario: Rate limited

- **Given** a task whose model call was refused with HTTP 429 as a rate limit
- **When** the task fails
- **Then** its error category is `Transient`

#### Scenario: Wrong key

- **Given** a task whose model call was refused with HTTP 401
- **When** the task fails
- **Then** its error category is `Permanent` and it is not retried automatically

### Requirement: Other failures are judged by their text

The system SHALL classify a failure that is only text by the words in it, ignoring case and trying transient words before permanent ones. Transient words include "timeout", "timed out", "connection refused", "network error" and "overloaded". Permanent words include "unauthorized", "access denied", "invalid model", "syntax error", "not found" and "404".

#### Scenario: Both kinds of word

- **Given** the error text "syntax error reported after connection timeout"
- **When** it is classified
- **Then** it is transient

#### Scenario: Permanent word

- **Given** the error text "Access denied to the folder"
- **When** it is classified
- **Then** it is permanent

### Requirement: Unrecognised errors are retried

The system SHALL treat error text it does not recognise as transient, and SHALL NOT retry a failed task that has no error text at all.

#### Scenario: Unknown wording

- **Given** a task that failed with the text "something odd happened"
- **When** it is classified
- **Then** it is transient and may be retried

#### Scenario: No error text

- **Given** a failed task with an empty error message
- **When** a recovery cycle runs
- **Then** the task is left Failed, and no fix task is filed for it

### Requirement: Refused work and spent attempts are permanent

The system SHALL treat an error that begins with "acceptance check failed" or "automatic attempts used up" as permanent, whatever other words it holds.

#### Scenario: Transient word inside a refusal

- **Given** a task that failed with "acceptance check failed after 2 reopen(s): the timeout setting is missing"
- **When** a recovery cycle runs
- **Then** the task is not retried

### Requirement: Failed commits are permanent

The system SHALL treat a failed git commit of a task's work as a permanent failure, while a run that reported success but changed no file fails with a transient error.

#### Scenario: Commit refused

- **Given** a finished task in a git project
- **When** the commit of its work fails
- **Then** the task becomes Failed with a permanent error and is not retried automatically

### Requirement: Retry limit

The system SHALL retry a failed task automatically at most 5 times.

#### Scenario: Retries used up

- **Given** a task that was retried 5 times and failed again with a transient error
- **When** a recovery cycle runs
- **Then** the task stays Failed

### Requirement: Wait after the first failure

The system SHALL retry a task's first transient failure no sooner than 1 minute after it, or after the wait the model provider asked for when that is longer.

#### Scenario: Provider asks for longer

- **Given** a task that fails for the first time with a rate limit asking for a wait of 10 minutes
- **When** a recovery cycle runs 5 minutes later
- **Then** the task is skipped, and becomes eligible once the 10 minutes have passed

### Requirement: Wait after later failures

The system SHALL make a task that fails again after an automatic retry eligible at the next recovery cycle, unless the model provider asked for a wait. No growing delay between retries takes effect.

#### Scenario: Third failure in a row

- **Given** a task that has been retried twice and fails again with a network error
- **When** the next recovery cycle runs
- **Then** the task is retried at once, with no extra wait

### Requirement: What a retry does

The system SHALL retry a task by adding one to its retry count, clearing its error category and next retry time, putting it back to Unassigned, clearing the escalations recorded on its plan and saving the task file immediately. Its error message then reads "Retry N/5 - Previous error: ", with no earlier error after it.

#### Scenario: First retry

- **Given** a failed task that may be retried, with a retry count of 0
- **When** a recovery cycle retries it
- **Then** it is Unassigned with a retry count of 1, and its error message starts with "Retry 1/5"

### Requirement: Failing provider holds retries back

The system SHALL stop automatic retries of tasks that ran on a model provider after 3 failed tasks in a row on that provider, for 10 minutes. Any finished task on the provider resets the count, and the count also restarts when a recovery check finds the last failure at least 5 minutes old.

#### Scenario: Provider outage

- **Given** three tasks in a row that failed on provider `openai`
- **When** a recovery cycle runs 5 minutes later
- **Then** failed tasks that ran on `openai` are skipped, and failed tasks of other providers are still retried

#### Scenario: Trial after the pause

- **Given** a provider whose 10 minutes have passed and whose tasks are being retried again
- **When** one more task fails on it
- **Then** its retries are held back for another 10 minutes

### Requirement: Provider pause survives a restart

The system SHALL store each provider's failure state in the database and load it at startup, so a pause that began before a restart still counts afterwards.

#### Scenario: Restart during a pause

- **Given** a provider whose retries were paused 2 minutes ago
- **When** the server restarts
- **Then** retries on that provider stay held back until the 10 minutes have passed

### Requirement: Giving up files a fix task

The system SHALL file a fix task of kind `failure` when recovery will not retry a failed task again, because its error is permanent or its 5 retries are used. The fix task says why, quoting at most 300 characters of the last error.

#### Scenario: Permanent error

- **Given** a project with the lifecycle layer on and a task that failed with "invalid model"
- **When** a recovery cycle runs
- **Then** a fix task appears in the same area saying the task "failed with an error that is not retried", and the failed task stays Failed

### Requirement: Failures that get no failure fix task

The system SHALL NOT file a fix task of kind `failure` for a failed fix task, for a task that failed its acceptance check, or for a task that used up its automatic attempts.

#### Scenario: Fix task fails

- **Given** a fix task that failed with a permanent error
- **When** a recovery cycle runs
- **Then** no further fix task is filed

### Requirement: Fix tasks need the lifecycle layer

The system SHALL file fix tasks only in projects with the lifecycle layer on. The exception is a fix task of kind `acceptance`, which is filed in every project.

#### Scenario: Layer off

- **Given** a project with the lifecycle layer off and a task that failed with a permanent error
- **When** a recovery cycle runs
- **Then** the task stays Failed and no fix task is filed

### Requirement: What a fix task holds

The system SHALL give a fix task a tag of its own, `[fix-<id>-<random>]`, a link to the failed task, the kind of failure, no dependencies, and the failed task's text without its tag and dependency clause. It takes the failed task's priority unless the kind of failure sets another.

#### Scenario: Fix for a tagged task

- **Given** a failed High priority task whose text starts with `[api-1]` and names a dependency
- **When** a `failure` fix task is filed for it
- **Then** the fix task is Unassigned with High priority, its text names `api-1` without starting with that tag, and tasks waiting on `api-1` do not treat the fix as that task

### Requirement: One fix task per task and kind

The system SHALL keep at most one standing fix task of a kind for each task. A fix task stands until it is Done, so one that failed or was cancelled still stands and prevents another.

#### Scenario: Next cycle

- **Given** a failed task that already has an unfinished fix task of kind `failure`
- **When** another recovery cycle runs
- **Then** no second fix task is filed

### Requirement: Fix tasks are worked first

The system SHALL start fix tasks before other ready tasks of the same priority, and among them first the one whose failed task the most other tasks in its area wait on, directly or through others.

#### Scenario: Two fixes

- **Given** two ready fix tasks of Normal priority, one for a task that four others wait on and one for a task nothing waits on
- **When** ready tasks are ordered
- **Then** the fix for the task with four waiting comes first, and both come before other Normal tasks

### Requirement: A finished fix reruns the failed task

The system SHALL put a failed task back to Unassigned when a fix task for it is finished after the failure. Its error, retry count and acceptance attempts are cleared, and the rerun counts as one automatic attempt.

#### Scenario: Fix done

- **Given** a failed task with 5 used retries and an unfinished fix task
- **When** the fix task becomes Done
- **Then** the failed task is Unassigned with a retry count of 0

### Requirement: Fix rounds end with a person

The system SHALL NOT rerun a task after its fix when the task has used its automatic attempts (`KoboldLair:Verification:MaxAutomaticAttempts`, 8 by default). It then waits on a decision card that lists what was tried, or fails for good when no card can be raised.

#### Scenario: Attempts used up

- **Given** a failed task that has had 8 automatic attempts, on a server that stores decisions
- **When** its fix task becomes Done
- **Then** the task does not run, and a card starting "Automatic attempts used up:" waits on a person

### Requirement: Recovery retries are not automatic attempts

The system SHALL count a task's recovery retries separately from its automatic attempts: a retry after a transient failure does not use up the automatic attempt limit.

#### Scenario: Retry after a network failure

- **Given** a task with 2 automatic attempts counted that failed with a network error
- **When** a recovery cycle retries it
- **Then** its retry count grows by one and its automatic attempts stay at 2

### Requirement: Listing failed tasks in chat

The system SHALL list, through the `retry_failed_task` tool with action `list`, the failed tasks of every project on the server, grouped by project. Each entry has the first 8 characters of the task's id, its text and its error. For a project with no live supervisor the task files are read instead.

#### Scenario: After a restart

- **Given** a project with a failed task and no live supervisor
- **When** the tool is called with `list`
- **Then** the failed task is listed with its project's name and id

#### Scenario: Nothing failed

- **Given** no failed task in any project
- **When** the tool is called with `list`
- **Then** the reply says no failed tasks were found

### Requirement: Retrying one task in chat

The system SHALL put one failed task back to Unassigned through `retry_failed_task` with action `retry` and the task's full id, without waiting for a recovery cycle. The error category and the provider's state do not matter.

#### Scenario: Permanent error retried by hand

- **Given** a task that failed with a permanent error
- **When** the tool is called with `retry` and its full id
- **Then** the task is Unassigned with its error cleared, and the reply names its project

#### Scenario: Task is not failed

- **Given** a task that is Working
- **When** the tool is called with `retry` and its id
- **Then** the task is unchanged and the reply says it is not in Failed status

#### Scenario: Shortened id

- **Given** a failed task shown in the list by the first 8 characters of its id
- **When** the tool is called with `retry` and only those 8 characters
- **Then** nothing changes and the reply says the task was not found in any project

### Requirement: Retrying all failed tasks of a project

The system SHALL put every failed task of a project back to Unassigned through `retry_failed_task` with action `retry_all` and the project's id, and say how many it reset. With at least one live supervisor it resets the tasks those supervisors hold; with none it changes the task files.

#### Scenario: Several failed tasks

- **Given** a project with a live supervisor holding 3 failed tasks
- **When** the tool is called with `retry_all` for that project
- **Then** all 3 are Unassigned and the reply says 3 tasks were reset

#### Scenario: Unknown project

- **Given** an id that names no project
- **When** the tool is called with `retry_all` and that id
- **Then** nothing changes and the reply says the project was not found

### Requirement: A manual retry keeps the retry count

The system SHALL keep a task's retry count and automatic attempts when a person retries it, so a manual retry does not grant a new set of automatic retries.

#### Scenario: Manual retry after five automatic ones

- **Given** a task that failed after 5 automatic retries
- **When** a person retries it and it fails again with a transient error
- **Then** recovery does not retry it

### Requirement: Retry reopens a finished project

The system SHALL put a project that is AwaitingVerification, Verified, Completed or Failed back to InProgress when a task in it is retried from chat, and say so in the reply.

#### Scenario: Failed project

- **Given** a project with status Failed that holds a failed task
- **When** that task is retried with the tool
- **Then** the project is InProgress and the reply says which status it was reopened from

### Requirement: Refused work is sent back

The system SHALL send a finished task back to run when its checks find something unmet, up to `KoboldLair:Verification:MaxAcceptanceReopens` times (2 by default). The findings are added to the task's text and its plan is revised. Each return counts as one automatic attempt.

#### Scenario: First refusal

- **Given** a finished task whose promised file is missing
- **When** the acceptance check runs
- **Then** the task is Unassigned, not Done, and its text gains "Acceptance check failed (attempt 1): " followed by the finding

### Requirement: Work refused too often goes to a person

The system SHALL commit a task's work and hold the task on a card for a person when its checks fail again after the last allowed return. The card lists each attempt's findings.

#### Scenario: Third refusal

- **Given** a project with the lifecycle layer on and a task already sent back 2 times
- **When** its checks fail again
- **Then** the task waits in the Verify state on a card offering Approve, a note, or "Handle it automatically"

#### Scenario: No person can be asked

- **Given** the same task in a project with the lifecycle layer off, or on a server that stores no decisions
- **When** its checks fail again
- **Then** the task becomes Failed with "acceptance check failed after 2 reopen(s): " and the findings, and a fix task is filed

### Requirement: Priority of an acceptance fix

The system SHALL give the fix task of kind `acceptance` Critical priority when an unmet finding is a missing export, and High priority otherwise.

#### Scenario: Missing export

- **Given** a task that fails for good with a finding that begins "Export "
- **When** its fix task is filed
- **Then** the fix task's priority is Critical

### Requirement: Work no check could judge goes to a person

The system SHALL commit the work and hold a finished task on a review card when nothing was found unmet but something could not be checked, including a check that could not run. On a server that stores no decisions the task fails instead.

#### Scenario: Check could not run

- **Given** a finished task whose acceptance check throws an error
- **When** the check ends
- **Then** the task is not Done and waits on a review card saying the check could not run

### Requirement: Answering a card for finished work

The system SHALL mark the held task Done when the answer starts with "Approve", in any letter case. On a card for work refused too often, "Handle it automatically" fails the task and files a fix task. Any other answer sends the task back with the text as the finding, even past the return limit.

#### Scenario: Approved with a remark

- **Given** a task waiting on a review card
- **When** a person answers "approve, tidy the names later"
- **Then** the task is Done

#### Scenario: Rejected past the limit

- **Given** a task already sent back 2 times and waiting on its card
- **When** a person answers "the total is still wrong"
- **Then** the task is Unassigned with that note in its text, and no automatic attempt is counted

### Requirement: Minor findings do not hold a task back

The system SHALL let a task be Done when its only findings are advisory, and put them in one Low priority fix task of kind `advisory`. The advisory findings of such a fix task are only logged.

#### Scenario: Only a comment to tidy

- **Given** a project with the lifecycle layer on and a finished task whose only finding is advisory
- **When** its checks end
- **Then** the task passes and a Low priority fix task quoting the finding is filed

### Requirement: Failed plan steps use the same classification

The system SHALL classify the reason a worker gives for a failed plan step by its text. A step with a transient reason goes back to pending, up to 3 times by default; one with a permanent reason, or no reason at all, fails for good.

#### Scenario: Transient step failure

- **Given** a plan step that has not been retried
- **When** the worker marks it failed with "connection refused"
- **Then** the step is pending again with one retry counted

#### Scenario: No reason given

- **Given** a plan step in progress
- **When** the worker marks it failed without a reason
- **Then** the step is failed and not retried
