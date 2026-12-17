---
id: TASK-318
parent: STORY-059
feature: null
status: todo
blocked: 'waits on Birko.AI: write_file with no content must be an error, not an empty file'
priority: P2
assignee: agent
created: 2026-12-17
depends-on: []
blocks: []
findings: [CR-5]
pr: null
github-issue: null
jira-key: null
---

# write_file with no content writes an empty file and reports success (Birko.AI)

## Context

Split out of TASK-283 (CR-5). Birko's `WriteFileTool` (`Birko.AI/Tools/WriteFileTool.cs`, about line 27) reads a
missing `content` as the empty string, writes an empty file and replies OK, though its schema marks `content` required.
The fix belongs upstream in Birko.Framework, which every consumer of the tool shares; this task only takes the Birko
revision that carries it. TASK-283 already keeps an empty file from completing a step in KoboldLair, so this is defence
in depth: a model that forgets `content` hears it at once rather than at the step's check.

Also upstream, seen while fixing TASK-283: Birko's `FileModificationValidator` compares a file's write time with the
step's start with no slack, so a file modified in the same clock tick reads as not modified. Harmless in real runs.

## Acceptance criteria

- [ ] Birko.AI's `write_file` with no `content` returns an error and writes nothing (an explicit empty string stays allowed)
- [ ] `FileModificationValidator` allows for the file system's coarse write-time tick
- [ ] KoboldLair builds and its suite passes on the Birko revision that carries it

## Out of scope

- KoboldLair's own step checks (TASK-283)

## Human test plan

N/A — fully covered by automated tests.
