---
id: TASK-299
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-30]
pr: null
github-issue: null
jira-key: null
---

# Wyrm's pre-analysis accepts an empty or broken reply as a recommendation with no constraints

## Context

`WyrmPreAnalysisAgent.AnalyzeSpecificationAsync` (`Agents/WyrmPreAnalysisAgent.cs`, end of the method) replaces an
empty reply with `"{}"` and returns it. Downstream that is a recommendation with no constraints, no out-of-scope
list and no verification steps, and the project moves on to Wyvern as if analysed. Wyvern, by contrast, throws on
an empty reply and asks once for a JSON repair (`WyvernAgent.RepairJsonAsync`, TASK-265). Wyrm's constraints are
what Kobolds are held to, so losing them silently is the costly direction.

**Wider than filed (re-verified 2026-12-18).** `WyrmProcessingService.RunWyrmAsync` catches any failure of the
analysis or its parsing (no JSON in the reply, JSON that does not parse, an `Error:` reply from a failed provider
call) and writes a default recommendation (`general` / `coding`, no constraints) instead, then moves the project to
`WyrmAssigned`. So a provider outage passes every new project to Wyvern unanalysed. Same root cause, fixed here: an
unusable pre-analysis leaves the project New, with the reason in its error message, and the next cycle retries it.

## Acceptance criteria

- [x] An empty reply fails the pre-analysis (the project stays New and is retried), never `{}`
- [x] A reply that is not valid JSON is asked to be repaired once with the parser's error, as Wyvern's is
- [x] A recommendation with an empty `AnalysisSummary` is treated as unusable
- [x] Tests for the three cases

## Out of scope

- Moving the JSON schema or the agent-type list (TASK-304)

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `WyrmPreAnalysisAgent`: drop the `"{}"` substitution, so an empty reply throws (`ExtractJson`). Add
   `RepairJsonAsync(broken, parserError)`, Wyvern's one repair (TASK-265), and `RecommendAsync`, which analyses,
   parses, asks for one repair on a `JsonException`, and throws `InvalidOperationException` for a null result or an
   empty `AnalysisSummary`.
2. `WyrmProcessingService.RunWyrmAsync`: use `RecommendAsync`; remove the default-recommendation fallback. Any
   failure is logged, written to `Tracking.ErrorMessage` (cleared on success), and the project stays New, with no
   `wyrm-recommendation.json` written. An internal constructor seam makes the agent for a test.
3. Tests (`WyrmPreAnalysisTests`): empty reply, invalid JSON repaired, invalid JSON whose repair is broken, empty
   summary, a good reply; and the service leaving a project New with no recommendation file on an empty reply.
4. CLAUDE.md's Wyrm bullet.

Files: `Agents/WyrmPreAnalysisAgent.cs`, `Server/Services/WyrmProcessingService.cs`, a new test file, CLAUDE.md.

## Outcome

Wyrm's pre-analysis now refuses an unusable reply instead of replacing it. `WyrmPreAnalysisAgent.RecommendAsync`
throws for an empty reply (no more `{}`), asks once for a repair of JSON that does not parse (with the parser's error,
as Wyvern does), and throws when the repair is still broken or the recommendation has no `AnalysisSummary`.
`WyrmProcessingService` no longer writes a default recommendation (`general` / `coding`, no constraints) on any
failure: the project stays New, its error message says why (cleared on success), no `wyrm-recommendation.json` is
written, and the next cycle retries it.

**Proof (step 6).** With the old behaviour put back through the new API (the `{}` substitution, and a catch-all
returning the default recommendation), 5 of 6 new tests failed: `An_empty_reply_is_no_recommendation`,
`A_reply_that_is_not_valid_json_is_repaired_once_with_the_parsers_error`,
`A_repair_that_is_still_not_valid_json_fails_the_pre_analysis`, `A_recommendation_with_no_summary_is_unusable`,
`A_project_whose_pre_analysis_is_unusable_stays_new_with_the_reason_and_gets_no_recommendation`. Contract pin, not
evidence: `A_usable_reply_is_the_recommendation`. Full suite 1580/1580.

**Judgement calls.**
- The service's fallback was pulled in: it is the same root cause and the wider one (a provider outage sent every new
  project to Wyvern unanalysed).
- A failed project stays New (the criterion), not `Failed`: a provider outage ends, and `Failed` would need a person to
  retry every project it touched. The cost is an unbounded retry for a reply that is never usable: TASK-319.
- The error message is written on the stored project, not the copy the run holds, so a pause made during the run is
  not overwritten.
- A failure of `ProjectConventions.ApplyAsync` now fails the pre-analysis too, where it used to fall back to the default.

**Flagged, not fixed.** TASK-319 (P3): a project whose pre-analysis is never usable is retried every minute without
limit.

## Progress log

- step 2 — picked; ranked above TASK-297 because both silently drop the project's constraints, but this one loses them for every task of the project and is reached by any failed or empty Wyrm reply (a provider outage included), while TASK-297's loss is on the no-plan run path only
- step 3 — verified: rescoped wider: the service's catch-all fallback writes a default recommendation for any failure (no JSON, bad JSON, provider error) and advances the project; Context updated, criteria unchanged
- step 3b — planned: /tasks plan --no-grill (two files, 4 criteria)
- step 4 — layer: local (Birko's `ExtractJson` already throws on an empty reply; the `{}` and the fallback are DraCode's)
- step 5 — fix in `Agents/WyrmPreAnalysisAgent.cs`, `Server/Services/WyrmProcessingService.cs`, CLAUDE.md; tests in `Tests/Services/WyrmPreAnalysisTests.cs`; suite 1580/1580 green; spawned TASK-319
- step 6 — reverted fix: 5/6 failed; fix-dependent = the five named in the Outcome; contract pins = A_usable_reply_is_the_recommendation
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
