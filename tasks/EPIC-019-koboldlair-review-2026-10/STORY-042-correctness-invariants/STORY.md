---
id: STORY-042
parent: EPIC-019
status: done
created: 2026-10-08
theme: correctness-invariants
---

# Correctness & invariants

## User story

As the KoboldLair engine, I want per-run tool state isolated between parallel Kobolds and shutdown to drain without blocking the host, so that concurrent runs and restarts do not corrupt each other's work.

## Closed

2026-12-01: every task is done, TASK-244 last (a held copy of a specification no longer saves over newer
changes).
