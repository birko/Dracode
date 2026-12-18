---
id: TASK-300
parent: STORY-059
feature: null
status: done
picked-by: fix-next
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-31]
pr: null
github-issue: null
jira-key: null
---

# Kobolds are told to confirm with ask_user, a tool that always answers with an error on the server

## Context

`Drake.cs:793-797` adds to a Kobold's context, for a project with external paths: "use the ask_user tool to confirm
the location with the user before creating files there". A Kobold's agent keeps Birko's default tools, `ask_user`
among them, and on the server nothing sets a `PromptCallback`, so the tool returns "Error: Console input not
available in library mode" (`Birko.AI/Tools/AskUserTool.cs`, about line 77). The confirmation never happens, and
the model is left to decide. The tool meant for this is `ask_human` (TASK-021), which parks the task. `display_text`
is equally useless on a server run.

## Acceptance criteria

- [x] The instruction names `ask_human`, and is only given on a run that has it
- [x] A Kobold on the server does not hold `ask_user` or `display_text`
- [x] A test fails if a Kobold's prompt names a tool the Kobold does not hold

## Out of scope

- The CLI (`DraCode/Program.cs`), where `ask_user` has a prompt callback and works

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

Drafted 2026-12-18 by `/fix-next` step 3b (`--no-grill`: nobody to grill).

1. `Kobold`'s constructor removes `ask_user` and `display_text` from its agent: no person reads a server run's console
   (nothing in DraCode sets a prompt callback; the ad-hoc `/kobold` path neither).
2. `Drake.ExternalLocationNote(canAskHuman)`: with plan runs (`ask_human` is offered on them), "use the ask_human tool
   to confirm the location with a person"; without, do not create a new project or directory outside the workspace
   and the referenced projects, since no one can confirm it during the run.
3. Tests (`DraCode.KoboldLair.Tests/Agents/KoboldToolNamesTests.cs`): for a planless run with the planless note and both
   plan paths with the plan note, every tool name the system prompt or a message names is a tool the model was
   offered; a Kobold holds neither `ask_user` nor `display_text`.

## Outcome

**The fix.** Kobolds of a project with external paths were told to "use the ask_user tool to confirm the location with
the user" before creating a new project or directory outside them. They held Birko's default `ask_user`, which on the
server always answers with an error (nothing sets a prompt callback), so the confirmation never happened and the model
decided alone. Now:
- a Kobold's agent holds neither `ask_user` nor `display_text` (its constructor removes them; no person reads a server
  run's console);
- the note (`Drake.ExternalLocationNote`) names `ask_human`, which asks a person, when the Drake runs plans (the
  Kobold offers `ask_human` on plan runs), and otherwise says not to create such a location, since no one can confirm it
  during the run.

**Step 6, the mutation proof** (`KoboldToolNamesTests`, 5 tests), every mutation restored after:
- The note naming `ask_user` again: 3/5 failed — both plan-run tests and `The_note_names_ask_human_only_when_the_run_can_ask`.
- The Kobold keeping `ask_user` and `display_text`: 1/5 — `A_Kobold_holds_neither_ask_user_nor_display_text`.
- The note naming `ask_human` on a run without it: 2/5 — `A_planless_run_names_only_tools_it_holds` and the note test.
- Every test failed under at least one mutation: no pure pin.
- **Not covered by a test:** Drake's choice of note (`_planningEnabled` with a planner and plan service) is one line,
  checked by the build; no test builds a Drake around a project with external paths.

**Judgement calls.**
- Criterion 3's test reads every model call of the three run paths (system prompt and messages) for any known tool
  name (Birko's default set and KoboldLair's run tools) and fails when one is named that the call did not offer. It
  catches a tool named in a prompt, not a tool described in other words.
- Without plan runs the note forbids the new location rather than staying silent: the model would otherwise decide
  alone, which is the defect.

**Flagged, not fixed.** The Drake-side choice of note has no test → TASK-324, whose seam lets a test summon a Kobold through a Drake.

## Progress log

- step 2 — picked; ranked above TASK-322 because a Kobold told to confirm a location with a tool that always errors decides alone where to create files outside the workspace (a silent wrong result), where TASK-322 delays other projects' analyses; TASK-301's error is visible to the model
- step 3 — verified: held. `Drake.cs` (about line 756) names `ask_user` for projects with external paths; Kobolds keep Birko's default `ask_user` and `display_text`, and nothing in DraCode sets a prompt callback. `ask_human` is offered only on plan runs (`AddAskHumanTool`)
- step 3b — planned: drafted inline in the plan verb's shape, --no-grill (several files, three criteria)
- step 4 — layer: local
- step 5 — fix in Orchestrators/Drake.cs, Models/Agents/Kobold.cs; tests in DraCode.KoboldLair.Tests/Agents/KoboldToolNamesTests.cs; 5/5 targeted green
- step 6 — mutations: note names ask_user 3/5; tools kept 1/5; note ignores the flag 2/5; fix-dependent = all five; contract pins = none; Drake's choice of note not covered by a test; full suite 1634/1634
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
