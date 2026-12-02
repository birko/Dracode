---
id: TASK-133
parent: STORY-040
feature: null
status: done
priority: P2
assignee: ai
created: 2026-10-08
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Use Birko conversation checkpoints; fix restored turns reading back empty

## Context

`ConversationCheckpoint.cs` (55) and `KoboldPlanService` L621–770. Today restored messages' text reads as `""`, and the 50-message trim can split a tool_use from its tool_result.

Framework side: Birko TASK-535 in `Framework/Birko.Framework/tasks/EPIC-019-birko-backports-from-dracode`.

## Acceptance criteria

- [x] Save / restore via the framework
- [x] A resumed Kobold sees its prior text and tool turns
- [x] Local checkpoint code deleted (a reader for files saved before it stays, by decision)

## Out of scope

- The framework change itself (Birko TASK-535)

## Human test plan

N/A — covered by the existing tests unless a criterion says otherwise.

## Implementation plan

Decided with the user 2026-12-02: a checkpoint file saved by the old code is **converted on load**, so a task paused
for a person's answer before the upgrade still resumes with its conversation. The alternative, discarding it, would
restart the step without that conversation.

- The per-task file keeps DraCode's own wrapper (`TaskConversationCheckpoint`, renamed from `ConversationCheckpoint` so
  it cannot be confused with Birko's): the step index, the batch steps, the save time, and now `Conversation`, which is
  Birko's `ConversationCheckpoint.Serialize` output, with `MessageCount`.
- **Save:** Birko's `ConversationTrimmer.Trim` to 50 messages, then `Serialize`.
- **Restore:** `Deserialize`.
- **An old file** (`messages` with each content as JSON) is converted:
  - each content through `ContentFromJson`;
  - a tool result whose call was trimmed away is dropped;
  - a conversation that would not open with a user turn gets a one-line note that its start was trimmed;
  - then the trim.

## Notes

- **Done 2026-12-02.**
  - The local `ConversationCheckpoint` / `CheckpointMessage` and the hand-made restore are gone.
  - `KoboldPlanService` saves through Birko's trimmer and checkpoint, and restores through it.
  - `Kobold` reads `MessageCount`.
  - The old-file reader is `TaskConversationCheckpoint.Messages` plus `KoboldPlanService.WithoutOrphanedToolResults`.
    Remove them once no task paused before this upgrade can be waiting.
- **Found while writing it.** `ContentBlock` has no JSON names of its own and serializes as `Type` / `Id`. Reading the
  blocks as `type` / `id` found nothing, which would have dropped every tool result of a converted file as orphaned.
  The reader serializes with camelCase, and a test now requires a surviving result to be kept.
- **Tests.**
  - `KoboldCheckpointTests` (5):
    - restored text, tool calls and results, with the step and batch kept;
    - a trim at 55, 56 and 57 messages keeps the first user message and never splits a call from its result;
    - an old file resumes with its text, its surviving result kept, its orphan dropped, and a user turn first.
  - `KoboldRunHooksTests` now reads the conversation from `Conversation`.
  - Mutations:
    - trimming by count fails the 3 trim tests;
    - deserializing as plain JSON fails 5, among them the existing "an answer already in the restored conversation is
      not delivered again", the duplicate-answer effect of the empty-text bug;
    - PascalCase block names fail the old-file test.
  - Full suite 999/999.
- **Human test:** N/A, as planned. A resumed run with a real model is the existing resume tests' ground.
