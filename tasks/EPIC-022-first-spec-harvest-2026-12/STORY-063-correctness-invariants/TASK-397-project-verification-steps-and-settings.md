---
id: TASK-397
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-179, SH-180, SH-181, SH-184, SH-182, SH-183, SH-185, SH-186, SH-187]
pr: null
github-issue: null
jira-key: null
---

# Project verification: skipped builds, no retry, dead settings

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-179 (P2).** After verification gives up, retry_verification always refuses, although the report tells the person to retry the verification.
  - Where: `DraCode.KoboldLair.Server/Services/DragonService.cs:2644`
  - When: Verification gives up (e.g. the tool is not installed), the person fixes the cause and asks to retry the verification.
  - Fix: Let RetryVerification accept a Failed project whose VerificationStatus is Failed: set AwaitingVerification and clear the error.
- **SH-180 (P2).** An empty VerificationSteps list from Wyrm disables both the checks and auto-detection, and Wyrm's prompt shows an empty list.
  - Where: `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:88`
  - When: Wyrm's reply leaves VerificationSteps empty or out; the finished project is Completed without a build.
  - Fix: Auto-detect when the list is null or empty, and show an example step in the output format.
- **SH-181 (P2).** A cancelled verification fix counts as open forever, so a check that fails again gets neither a fix nor a give-up and the project stays InProgress.
  - Where: `DraCode.KoboldLair/Services/VerificationFixTasks.cs:91`
  - When: A person cancels a 'Fix build failure:' task while the build still fails.
  - Fix: Treat Cancelled as closed in both checks (counting it as a used round, or give up saying the fix was cancelled).
- **SH-184 (P2).** KoboldLair:Verification:Enabled and SkipForImportedProjects are shipped in appsettings.json but no code reads them.
  - Where: `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:40`
  - When: An imported project finishes its tasks: its checks run, and may file fix tasks or fail the project. Or an operator sets Enabled=false.
  - Fix: Read both, completing the project as Skipped; or, as imported projects now have their own check folder (TASK-179), remove SkipForImportedProjects.
- **SH-182 (P3).** A timed-out check can pass under a contains: or not_contains: criterion.
  - Where: `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:51`
  - When: A step with a contains:/not_contains: criterion hangs and is killed at its limit.
  - Needs: a model-written contains:/not_contains: criterion
  - Fix: Return TimedOut from RunCommandAsync and fail the check on it.
- **SH-183 (P3).** A step priority in another case silently becomes Medium, so a failing critical build no longer blocks completion.
  - Where: `DraCode.KoboldLair.Server/Services/VerificationCheckRunner.cs:28`
  - When: Wyrm writes "priority": "critical" and that build fails.
  - Fix: Parse ignoring case, and compare ignoring case in PostTaskVerificationFailuresAsync.
- **SH-185 (P3).** An error in verification itself repeats every cycle without end and notifies nobody.
  - Where: `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:181`
  - When: wyrm-recommendation.json does not parse, or the verification-fixes JSON is unreadable when a check fails.
  - Fix: Count errors in a row and go through GiveUp (Failed plus notification) after a few.
- **SH-186 (P3).** Auto-detection matches stack keywords as substrings, so JavaScript is taken for Java and MongoDB or Django for Go.
  - Where: `DraCode.KoboldLair.Server/Services/WyvernVerificationService.cs:276`
  - When: The recommendation has VerificationSteps null and a stack naming JavaScript, MongoDB or Django.
  - Fix: Match keywords as whole words, preferably confirmed by the project's files; fix together with SH-180.
- **SH-187 (P3).** skip_verification tells the person the project is now 'Verified', but it becomes Completed.
  - Where: `DraCode.KoboldLair/Agents/Tools/SkipVerificationTool.cs:62`
  - When: A person asks Dragon to skip a project's verification.
  - Fix: Say 'Completed' (verification skipped) in the reply.

## Acceptance criteria

- [x] SH-179 no longer happens
- [x] SH-180 no longer happens
- [x] SH-181 no longer happens
- [x] SH-184 no longer happens
- [x] SH-182 no longer happens
- [x] SH-183 no longer happens
- [x] SH-185 no longer happens
- [x] SH-186 no longer happens
- [x] SH-187 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — covered by automated tests.

## Implementation plan

1. **SH-179.** `ProjectService.RetryVerification` also takes a project failed because its verification gave up, known by its
   error message: one failed for another reason is still refused.
2. **SH-180, SH-186.** An empty list counts as none, and `VerificationStepDetector` chooses by the build files found (up to three
   folders deep, each step in its file's folder), not by words. Commands that could never pass were corrected with it: npm
   scripts only when present, Gradle with Gradle, CMake configured first. Wyrm's output format shows an example step.
3. **SH-181.** A cancelled fix is no longer open; the check then gives up, saying the fix was cancelled.
4. **SH-182, SH-183.** A timed-out check fails; a priority is read in any case, after each task too.
5. **SH-184.** Both settings are read. `SkipForImportedProjects` is shipped off, so imported projects are still verified.
6. **SH-185.** Three errors in a row give up like any other verification, with the notification.
7. **SH-187.** The reply says 'Completed'.

Tests: `VerificationGiveUpTests`, `VerificationStepDetectorTests`, `VerificationCheckRunnerTests`, `VerificationFixLimitTests`,
`CompletionPathTests`, `CouncilAccessTests`.
