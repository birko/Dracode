---
id: STORY-059
parent: EPIC-021
status: in-progress
created: 2026-12-15
theme: correctness-invariants
---

# Correctness & invariants

## User story

As a person who leaves a project to KoboldLair, I want a task to be Done only when its work is there, and every
automatic loop to end at me or at a terminal state, so that I can trust the board without reading the logs.

## Behaviour

- Done needs evidence: no failed step, no failed critical verification, a run that finished
- Every retry, reopen, fix, revision and rerun is counted against one budget per task
- A blocked or failed task is always held by something that will retry it or tell a person
- Task state survives a kill at any point, and a model's malformed or cut reply does not fail the task
