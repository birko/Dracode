---
id: TASK-335
parent: STORY-061
feature: null
status: done
picked-by: fix-next
priority: P3
assignee: agent
created: 2026-12-22
depends-on: []
blocks: []
findings: [CR-43]
pr: 258
github-issue: null
jira-key: null
---

# Kobold specification watch: the version and hash check in a class of its own

## Context

Filed by TASK-311, which split `Kobold.cs` along the first two of the seams the review named (CR-43): the prompt text
went to `KoboldPromptBuilder`, `RunOutcomePolicy` already stood alone (TASK-282), and the basic plan path was deleted.
`Kobold.cs` is 1,979 lines after it. This is one of the seams left.

`Kobold.EnsureCurrentSpecificationAsync` (TASK-297) and `SpecificationChangeNote` (TASK-320) check whether the
specification changed since the task was assigned and replace only its text in the context. They sit in `Kobold`
beside the run paths, reading `_assignedSpecificationText`, the version and the path.

## Acceptance criteria

- [x] A `SpecificationWatch` class owns the version and hash check, the text replacement and the change note, with
      its own tests; every run path calls it as before
- [x] No behaviour change: the existing suite passes

## Out of scope

- The other seams of CR-43 (each its own task)

## Human test plan

N/A — fully covered by automated tests.
## Outcome

Whether a task's specification changed since it was assigned is now decided by its own class, `SpecificationWatch`
(`Models/Agents/SpecificationWatch.cs`).
- **What it holds:** what the task was assigned (the path, the version, the hash, and the specification's own text
  inside the context).
- **What it does:** `CheckAsync` checks the version in `specification.features.json` and the content hash, and returns
  the context with only the specification's text replaced (TASK-297). `ChangeNote` gives what a run resumed from an
  older conversation is told (TASK-320).
- **What stays in `Kobold`:** each Kobold holds one watch, made new by `AssignTask` and `Reset`.
  `EnsureCurrentSpecificationAsync` and `SpecificationChangeNote` are one-line calls to it, and its four fields are
  gone. `Kobold.cs` went from 1,706 to 1,605 lines.
- **No behaviour change.** The `StartWorkingAsync` guard on a missing path went too, since the check returns nothing
  without one.

**Tests.** `SpecificationWatchTests` has 10 cases:
- 6 for the check: unchanged; changed text replaced in place; a new version with the same text; text not found in
  the context; no baseline at assignment; no file;
- 4 for the note: the conversation holds the current text; it holds an older one; it holds a cut first prompt's
  fingerprint; the text is not in the context.

**Proof that the tests can fail.** Three mutations against the 26 specification tests (these 10, plus
`KoboldSpecificationCheckTests`, `ResumedSpecificationTests` and `FirstPromptBudgetTests`), each reverted and checked
with `cmp`:

| Mutation | Failed | Tests that failed |
|---|---|---|
| Version ignored | 1 | `A_new_version_with_the_same_text_counts_as_a_change` |
| The whole context replaced | 4 | `A_changed_text_replaces_only_the_specification_in_the_context`, and the 3 run-path cases of `KoboldSpecificationCheckTests.A_changed_specification_is_reloaded_with_the_constraints_and_the_rest_kept` |
| Fingerprint ignored | 2 | `A_first_prompt_cut_to_its_budget_holds_the_text_by_its_fingerprint`, `FirstPromptBudgetTests.A_resumed_conversation_given_the_specification_cut_is_not_told_it_changed` |

The other watch cases are contract pins on the moved code. Suite: 1782/1782.

**Judgement call.** The watch takes the context and returns a new one, rather than writing the Kobold's
`SpecificationContext` itself. So it holds only what the task was assigned, and it can be tested without a Kobold.

## Progress log

- step 2 — picked at the user's request (2026-12-22, TASK-333–335 now), last of the three
- step 3 — verified: held (EnsureCurrentSpecificationAsync and SpecificationChangeNote in Kobold, over four fields)
- step 3b — not planned: two files, 2 criteria, no feature:, no unknowns (the TASK-311 pattern)
- step 4 — layer: local
- step 5 — SpecificationWatch.cs; Kobold calls it; tests in SpecificationWatchTests (10); CLAUDE.md; suite 1782/1782
- step 6 — 3 mutations: 1/26, 4/26, 2/26 failed; fix-dependent = the tests named in the Outcome; contract pins = the other watch tests
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
