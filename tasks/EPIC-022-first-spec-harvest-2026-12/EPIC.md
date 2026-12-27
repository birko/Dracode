---
id: EPIC-022
status: planned
created: 2026-12-23
owner: ai
affects: [DraCode.KoboldLair, DraCode.KoboldLair.Server, DraCode.KoboldLair.Client, DraCode.KoboldLair.Discovery, DraCode, Birko.Security.OAuth.Server]
kind: review-intake
source: specs regen — 2026-12-23 first harvest (TASK-236, code at 5e2e449), docs/analysis/spec-harvest-2026-12-23.md
---

# First spec harvest 2026-12

## Area of concern

specs regen — the first harvest of KoboldLair's capability specs (TASK-236), 25 areas read in full on 2026-12-23 at commit
5e2e449. Nothing was run. A first harvest has no earlier spec to compare with, so its findings are not behaviour changes but
places where the code looked wrong while it was being described. The specs state that behaviour as it is.

238 suspected bugs, `SH-1` – `SH-238`: 30 confirmed in the code and filed as 17 tasks, 208 unverified and held by
TASK-359. None dropped yet; TASK-359 records drops in the report.

Line numbers are as read at 5e2e449. A fix changes what a spec says, so regenerate the area's spec with it.

## Success criteria

- Every task below is done, each with a regression test
- Every finding is confirmed, a duplicate, or dropped with its reason

## Stories

- [[STORY-062]] Security & tenancy — TASK-344, TASK-345, TASK-346, TASK-347, TASK-348, TASK-349, TASK-350
- [[STORY-063]] Correctness & invariants — TASK-342, TASK-343, TASK-351, TASK-352, TASK-353, TASK-354, TASK-355, TASK-356, TASK-357, TASK-358
- [[STORY-064]] Docs, i18n & coverage — TASK-359
