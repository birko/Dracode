---
id: TASK-409
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-193, SH-200, SH-201, SH-203]
pr: null
github-issue: null
jira-key: null
---

# Previews, notifications and the rendered plan

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-193 (P3).** A null humanTestPlan in analysis.json stops the whole plan rendering.
  - Where: `DraCode.KoboldLair/Services/ProjectPlanRenderer.cs:159`
  - When: Wyvern's reply holds "humanTestPlan": null for a task of a layer-on project.
  - Needs: lifecycle layer on
  - Fix: Write HumanTestPlan?.Where(...), or make the property's setter turn null into an empty list.
- **SH-200 (P3).** A folder whose index.html is a symlink is published without an index.html.
  - Where: `DraCode.KoboldLair/Services/PreviewService.cs:106`
  - When: Publishing a folder whose index.html is a symlink.
  - Needs: Previews:Path and Domain set
  - Fix: Check that the collected files contain a root index.html.
- **SH-201 (P3).** The notifications folder is derived differently from the project folder for names with invalid file name characters.
  - Where: `DraCode.KoboldLair.Server/Services/ProjectNotificationService.cs:192`
  - When: A project named with /, or on Windows with ? or :, gets a notification.
  - Fix: Take the folder from the project's Paths.Output, or use SpecificationService.SanitizeProjectName.
- **SH-203 (P3).** Reminder and keep texts always say 30 days, whatever Previews:ReminderDays is.
  - Where: `DraCode.KoboldLair.Server/Jobs/PreviewReminderJob.cs:22`
  - When: A reminder or Keep with ReminderDays not 30, or a second reminder after a Keep.
  - Needs: Previews configured; ReminderDays other than 30 (not for the after-Keep case)
  - Fix: Count the days from PublishedAt in the notification, and use ReminderDays in the keep reply.

## Acceptance criteria

- [ ] SH-193 no longer happens
- [ ] SH-200 no longer happens
- [ ] SH-201 no longer happens
- [ ] SH-203 no longer happens
- [ ] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-409` — leave empty until then._
