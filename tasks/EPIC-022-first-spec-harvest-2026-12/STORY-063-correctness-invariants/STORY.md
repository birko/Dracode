---
id: STORY-063
parent: EPIC-022
status: planned
created: 2026-12-23
theme: correctness-invariants
---

# Correctness & invariants

## User story

As a person who leaves a project to KoboldLair, I want what I decided, wrote and configured to survive its own upkeep,
so that I do not lose work to a reset, a restart or a cut-off file.

## Behaviour

- A file that cannot be read is an error, never an empty document
- Nothing KoboldLair does on its own deletes a person's files or settings
