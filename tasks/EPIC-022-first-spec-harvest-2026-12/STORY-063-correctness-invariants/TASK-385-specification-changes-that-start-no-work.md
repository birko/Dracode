---
id: TASK-385
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-52, SH-104, SH-56]
pr: null
github-issue: null
jira-key: null
---

# A changed specification that starts no work, or says it will

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-52 (P2).** A specification change while the project is AwaitingVerification does not trigger re-analysis.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs:1331 MarkSpecificationModified`
  - When: The specification is edited while the project's build and tests are being verified: the edit is saved, the project becomes Completed, and the new requirement is never planned.
  - Fix: Treat AwaitingVerification and Verified like Completed (and keep a running verification from overwriting the status); say so in the reply for Failed.
- **SH-104 (P2).** update_spec promises analysis within 60 seconds for a project that will not be analysed.
  - Where: `DraCode.KoboldLair/Agents/Tools/ProcessFeaturesTool.cs:213`
  - When: Dragon promotes a feature and calls update_spec before the person approved the specification; they are told Wyvern will process it, and nothing happens until approval.
  - Fix: Let the callback return whether the project will be processed, and in Prototype answer that approval is needed.
- **SH-56 (P3).** Approval stores a specification path relative to the projects path, but readers resolve it against the working directory.
  - Where: `DraCode.KoboldLair/Services/ProjectService.cs:1629-1645 ApproveProjectAsync`
  - When: The specification of an imported project is written through PUT /projects/{id}/specification, which does not set the path, and Dragon then approves the project.
  - Fix: Store specPath as an absolute path in ApproveProjectAsync, as every other writer does.

## Acceptance criteria

- [ ] SH-52 no longer happens
- [ ] SH-104 no longer happens
- [ ] SH-56 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-385` — leave empty until then._
