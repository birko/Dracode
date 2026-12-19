---
id: TASK-304
parent: STORY-060
feature: null
status: done
priority: P2
assignee: agent
created: 2026-12-15
depends-on: []
blocks: []
findings: [CR-36]
pr: null
github-issue: null
jira-key: null
picked-by: fix-next
---

# The valid agent types are typed out in four prompts, and the lists already disagree

## Context

The list of agent types a task may be given is written by hand in:

- `WyrmPreAnalysisAgent`'s system prompt ("VALID Agent Types"), with Quality: debug, test, refactor, documentation;
- the same agent's user message (rule 3 of "CRITICAL RULES"), which lists "Other: diagramming, coding, documentation"
  and leaves out `debug`, `test` and `refactor`;
- `WyrmAgent`'s system prompt (the delegator's catalogue);
- `WyvernAgent`'s system prompt ("VALID agentType Values").

`Services/AgentTypeValidator.cs` holds the list the code enforces and already renders it
(`GetValidTypesString`, used at `Wyvern.cs:1420`). A type added to the validator is unknown to the prompts until
someone edits four strings.

## Acceptance criteria

- [x] Each of the four prompts renders its list from `AgentTypeValidator` (grouped as today where the grouping helps)
- [x] Wyrm's user message no longer restates the list its system prompt carries
- [x] A test fails when a prompt names a type the validator does not know, or omits one it does

**Re-verified 2026-12-19:** the finding holds. Birko registers 21 types (AgentRegistration). Three of the four
lists matched them. Wyrm's user message (rule 3) left out debug, test and refactor, and filed documentation under
"Other", so a model that read rule 3 last was told those three types did not exist.

## Out of scope

- The delegator's per-type descriptions and selection rules, which stay prose

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. In `AgentTypeValidator`, add `PromptGroups`: the prompt's groups in order (Systems, Web, Media, Quality, Other),
   built from the registered types. A registered type that no group names goes to Other, and a group never names
   a type the registry lacks. Add `PromptList()`, which renders the `- **Group**: a, b, …` lines with the one note
   kept today (`coding (general fallback)`).
2. `WyrmPreAnalysisAgent` and `WyvernAgent` system prompts: replace the typed list with `PromptList()`.
3. Wyrm's user message, rule 3: drop the restated list and point at the system prompt's list. Keep the example
   and the area-name warning.
4. `WyrmAgent` (the delegator): keep each type's description as prose, in a dictionary keyed by type. Render the
   catalogue by iterating `PromptGroups`, one line per type.
5. `AgentTypePromptTests` checks that:
   - the rendered list names exactly the registered types;
   - each of the four prompts contains it (or, for Wyrm's user message, contains no list);
   - every lowercase bolded `**name**` in the delegator's prompt is a known type;
   - the delegator has a description for every registered type.
6. Mutations: add a type to a group that the registry lacks, remove a description, and restore the typed list in
   one prompt.

## Outcome

**The fix.** The list of agent types each prompt shows is now rendered from Birko's agent registry, and no longer
typed by hand. `AgentTypeValidator.PromptGroups` puts the registered types into the groups the prompts used before
(Systems, Web, Media, Quality, Other):
- a registered type no group names goes to Other;
- a type the registry lacks is left out.

`PromptList()` renders those groups as list lines. Where it goes:
- Wyrm's pre-analysis prompt and Wyvern's prompt use it.
- Wyrm's user message (rule 3) now points at the system prompt's list instead of restating it.
- The delegator (`WyrmAgent`) keeps each type's description as prose in `Descriptions` and renders its catalogue
  from the groups.

**Found while testing.** A first version initialised the groups in a static field. That runs before the validator's
static constructor registers the agents, so every list came out empty (4 of 5 tests failed). The groups are now
built lazily, after `AgentRegistration.RegisterAll()`.

**Proof (step 6).** Each check undoes part of the fix and counts the failing tests in `AgentTypePromptTests`:

| Mutation | Failed | Tests that failed |
|---|---|---|
| Groups not filtered by the registry, with an unknown `kotlin` added | 4/5 | groups, Wyrm pre-analysis, Wyvern, delegator |
| A delegator description removed | 1/5 | delegator |
| Wyrm's user message restating a list | 1/5 | user message |
| Wyvern's hand-typed list without `debug`, as Wyrm's message had it | 1/5 | Wyvern |
| A selection rule routing to an unknown type | 1/5 | delegator |
| The groups built eagerly (the bug above) | 4/5 | groups, Wyrm pre-analysis, Wyvern, delegator |

None of the tests is a contract pin: each fails under at least one of these mutations.

**Judgement calls.**
- The group names in the delegator changed from "Systems & Backend", "Web Technologies" and so on to the shared
  names (Systems, Web, …). One grouping for all four prompts is the point of the change.
- `javascript` and `typescript` each get their own line now; they used to share one.
- The selection rules stay prose, as Out of scope says. The test still checks that every type they bold
  (`**react**`) is registered, so a renamed type cannot leave a rule pointing nowhere.
- Rejected: building a whole prompt section from the registry, descriptions included. A new type then gets no
  description, and the test that fails is what makes someone write one.

**Flagged, not fixed.** Nothing.

## Progress log

- step 2 — picked (the user asked for it); next in rank after TASK-294 (blocked upstream) and TASK-327 (blocked upstream)
- step 3 — verified: held as written (three lists match the 21 registered types; Wyrm's user message omits debug, test and refactor)
- step 3b — plan present: written at the pick; used as the brief
- step 4 — layer: local
- step 5 — fix in AgentTypeValidator.cs (PromptGroups, PromptList), WyrmPreAnalysisAgent.cs, WyvernAgent.cs, WyrmAgent.cs (Descriptions, Catalogue); tests in DraCode.KoboldLair.Tests/Agents/AgentTypePromptTests.cs; 5/5 green; full suite 1688/1688
- step 6 — five mutations: groups not filtered by the registry 4/5 failed; a description removed 1/5; user message restating the list 1/5; Wyvern hand list without debug 1/5; delegator routing to an unknown type 1/5; restored, cmp clean
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
