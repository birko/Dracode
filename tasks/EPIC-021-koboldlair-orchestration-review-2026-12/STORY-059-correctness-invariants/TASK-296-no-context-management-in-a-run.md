---
id: TASK-296
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P1
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-27]
pr: null
github-issue: null
jira-key: null
---

# A run's conversation is never trimmed and tool output is uncapped, so a large read fails the task

## Context

- Birko's `Agent` never trims during a run. `ConversationTrimmer` runs only when a checkpoint is saved
  (`Services/KoboldPlanService.cs`, about line 732), and counts messages, not size.
- Tool output is returned whole: `ReadFileTool.cs` (about line 32), `RunCommandTool.cs` (81), `SearchCodeTool.cs`
  (90). `list_files` and `search_code` do not skip `node_modules` or `.git`.
- The first prompt holds the whole specification (`Kobold.cs:1672`) and a workspace file list that leaves out
  `node_modules` only at the root (`Kobold.cs:2009-2016`).
- When the context overflows, the provider answers 400, which classifies as a bad request, and the task fails.

Most of the fix is in Birko.Framework; file its task in that tree when this one is picked.

**Rescoped 2026-12-19 (fix-next step 3).** Birko TASK-1100 (`b86c7e41`) caps each tool result
(`AgentOptions.MaxToolResultCharacters`, 30,000) with a note saying how to get the rest, and `list_files` /
`search_code` skip `.git`, `node_modules`, `bin` and `obj` at any depth unless asked. The per-call trim and the
context-length classification live in Birko's agent loop: filed as Birko TASK-1105 (FIELD-1096), and taken into
KoboldLair by TASK-327, which waits on it. What is left here is KoboldLair's own: the first prompt's budget, the
workspace listing (it skipped `node_modules` and the rest only at the root), and the test that a large read continues.

## Acceptance criteria

- [x] Each tool result is capped, and a cut result says so and how to narrow the request (Birko TASK-1100)
- [x] `list_files` and `search_code` skip `.git`, `node_modules`, `bin` and `obj` at any depth unless asked for (Birko TASK-1100)
- [x] The first prompt has a size budget; what is cut is named in the prompt
- [x] The first prompt's workspace list skips those folders at any depth
- [x] Test: a run that reads a file larger than the cap continues

## Out of scope

- Summarising older turns with a model call
- The per-call trim and the context-length classification: Birko TASK-1105, taken by TASK-327

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. `FirstPromptBudget` (Models/Agents): the specification context cut at 40,000 characters at a line end, naming the
   sections left out and the specification's fingerprint; the workspace listed without entering ignored folders at any
   depth, at most 300 names and how many more.
2. Use it in the planless prompt, the plan prompt, the plan's file list and TASK-320's resume note; that check accepts
   the fingerprint, since a cut copy lacks the whole text.
3. `FirstPromptBudgetTests`: both run paths, the listing, the resume check, a read over the tool cap.
4. Prove: drop the cut, the listing filter, the file cap and the fingerprint check in turn.

## Outcome

A Kobold's first prompt now has a budget (`FirstPromptBudget`). A specification context over 40,000 characters has its
specification text cut at a line end, and what Drake put around it stays whole: Wyrm's guidance and the constraints
before it, the analysis, the project structure and the note about locations outside the project after it. A closing
line names the sections left out (20 at most, then how many more) and carries the specification's fingerprint. The
workspace list no longer enters `.git`, `node_modules`, `bin`, `obj` or `.vs` at any depth (it skipped them only at
the root) and names at most 300 files, then how many more and to use `list_files`. TASK-320's resume check accepts the
fingerprint, because a cut copy lacks the whole text and every resume would otherwise be told the specification
changed; its note is cut the same way. Each tool result is capped by Birko (TASK-1100).

- **Proof** (`FirstPromptBudgetTests`, 6 tests, each mutation restored and checked):
  - no specification cut: 3/6 failed (`A_planless_first_prompt_cuts_…`, `A_plan_run_cuts_…`, `A_resumed_conversation_…`);
  - no folder filter: 1/6 (`A_plan_run_cuts_the_specification_and_lists_no_dependency_or_build_folder_at_any_depth`);
  - no file cap: 1/6 (`A_workspace_list_over_its_budget_names_how_many_files_it_left_out`);
  - no fingerprint check: 1/6 (`A_resumed_conversation_given_the_specification_cut_is_not_told_it_changed`);
  - the tail of the whole context cut instead of the specification alone: 1/6
    (`Only_the_specification_text_is_cut_and_what_Drake_put_around_it_stays`).
  - `A_read_of_a_file_over_the_tool_result_cap_comes_back_cut_and_the_run_goes_on` is a contract pin for Birko's cap,
    not evidence of anything here.
- **Judgement calls.** The budget is a fixed 40,000 characters, not read from configuration or from the model's context
  window, which KoboldLair does not know. A per-model value would belong with Birko TASK-1105's per-call budget.
  A nested `bin` folder is now left out of the list too; that matches what Birko's `list_files` skips by default.
  The first version cut the tail of the whole context. Review found that this dropped the external-location note and
  the project structure, which Drake appends after the specification, so only the specification text is cut now.
- **Not fixed here:** the per-call trim and the context-length failure kind. Filed as Birko TASK-1105 (FIELD-1096;
  committed in Birko's tree as `b22a2cae`, not pushed, beside that session's own work). TASK-327 takes it into
  KoboldLair, blocked until then.

## Progress log

- step 2 — picked; ranked above TASK-294 by severity (an overflow fails every large task; a malformed call fails one run)
- step 3 — verified: rescoped: criteria 1-2 met by Birko TASK-1100; the per-call trim and the context-length kind filed as Birko TASK-1105 (b22a2cae, local) and spawned as TASK-327, blocked on it
- step 3b — planned inline (more than one file, five criteria)
- step 4 — layer: local (first prompt, listing); upstream parts as above
- step 5 — fix in Models/Agents/FirstPromptBudget.cs, Kobold.cs; tests in Agents/FirstPromptBudgetTests.cs
- step 6 — five mutations: 3/6, 1/6, 1/6, 1/6, 1/6 failed (named in the Outcome); contract pin = A_read_of_a_file_over_the_tool_result_cap_comes_back_cut_and_the_run_goes_on
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
