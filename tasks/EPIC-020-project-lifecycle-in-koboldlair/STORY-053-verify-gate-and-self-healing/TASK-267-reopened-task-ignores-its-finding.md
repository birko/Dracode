---
id: TASK-267
parent: STORY-053
feature: FEATURE-078
status: todo
priority: P1
assignee: agent
created: 2026-12-09
depends-on: []
blocks: []
findings: []
pr: null
github-issue: null
jira-key: null
---

# A task reopened by its checks does not act on what they found

## Context

Seen in both lifecycle-on live runs (2026-12-09):

- todo-cli: a stale docstring, named in round 2, was still there in round 3.
- todo-cli-2: the CLI never caught the `ValueError` that `storage.load_todos` raises. The intent checker named the fix
  three times, down to the lines (todo.py:35, 50, 74); each reopen's Kobold left it, and the task went to a person's card.

A reopen appends the findings to the task's text and revises the plan through the WrongApproach route, keeping finished
steps. The resumed Kobold works from the revised plan; whether that plan (and the Kobold's first prompt) carries the
findings as work to do is the question. A reopen that does not lead to the fix spends two rounds of model calls and ends
on a card.

## Acceptance criteria (to be settled in the grill)

- [ ] A reopened task's next run is given its findings as the first thing to fix (in the revised plan, the prompt, or both)
- [ ] The revised plan holds a step for each finding, or the reopen states why not
- [ ] Tests reproduce a reopen and show the findings reach the resumed run
- [ ] A live run in which a reopened task fixes what it was reopened for

## Human test plan

- [ ] In a lifecycle-on live run, a task reopened for a named bug fixes it in its next round

## Implementation plan

_Populated when picked._
