---
id: TASK-262
parent: STORY-023
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P3
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-07
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The dock never hangs on "Opening this project's conversation…"

## Context

Found 2026-12-07 in the live test of TASK-255.

1. A decision card was answered in the dock while Dragon was still answering. The dock showed "Sending your answer…
   it is taken once Dragon finishes what it is writing".
2. The person then opened another project.
3. The dock stayed on "Opening this project's conversation…" with the input disabled, and the other project's open
   card never showed.

Only a page reload recovered it. The answer did reach the server in the end.

## Acceptance criteria

- [ ] Reproduce it: an answer queued behind a running reply, then a project switch (a Playwright spec with a stubbed
      socket)
- [ ] The dock opens the new project and shows its cards whatever was queued in the old one, and the queued answer is
      either sent or the person is told it was not
- [ ] No uncaught exception in the console meanwhile

## Out of scope

- TASK-256 (the socket closing when Dragon cannot start)

## Human test plan

- [ ] Answer a card while Dragon is still replying, switch projects at once: the new project's conversation and cards
      appear

## Implementation plan

_Populated by `/tasks plan TASK-262` — leave empty until then._
