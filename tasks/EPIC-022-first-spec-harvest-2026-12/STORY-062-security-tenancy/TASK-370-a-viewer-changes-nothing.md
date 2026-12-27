---
id: TASK-370
parent: STORY-062
feature: null
# A viewer reads every project and changes none

## Context

Found by the first spec harvest. The finding's "counts as an admin on WebSockets" no longer meant changes: TASK-344, TASK-346
and TASK-361 check a permission for each. What was left on `main` at e32cc37a: a caller who only sees every project could
save over a project's Dragon conversation, use up its unread notifications and stop another person's reply, and the
`viewer` role was refused nearly every REST read.

## Acceptance criteria

- [x] A project's saved conversation and its notifications' read marks change only for its owner or a holder of `manage_projects`
- [x] So does stopping another person's Dragon reply
- [x] The `viewer` role reads every project over REST and changes none

## Out of scope

- Hiding, in the web client, what a viewer may not do; the server refuses it

## Human test plan

N/A — covered by automated tests.

## Implementation plan

_Populated by `/tasks plan TASK-370` — leave empty until then._
