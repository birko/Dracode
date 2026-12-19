---
id: TASK-318
parent: STORY-059
feature: null
status: done
picked-by: fix-next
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

**Rescoped 2026-12-19 (fix-next step 3).** Birko TASK-1100 (`b86c7e41`) carries the `write_file` fix: a missing or
null `content` is "Error: content is required" and writes nothing, `""` still writes an empty file, and a file that
exists is now an "Error: … already exists and was not written" rather than a "Warning:" read as success. The validator's
slack was filed upstream separately, as Birko TASK-1104 (a P4 feature, todo), so it leaves this task. What is left here:
take that revision and pin, through a Kobold's own run, that the tool it is offered refuses a missing `content`; nothing
in KoboldLair reads the old warning text (searched).

## Acceptance criteria

- [x] Birko.AI's `write_file` with no `content` returns an error and writes nothing (an explicit empty string stays allowed)
- [x] A Kobold's run that calls `write_file` without `content` hears the error and no file is written (a DraCode test)
- [x] KoboldLair builds and its suite passes on the Birko revision that carries it

## Out of scope

- KoboldLair's own step checks (TASK-283)
- `FileModificationValidator`'s write-time slack: Birko TASK-1104

## Human test plan

N/A — fully covered by automated tests.

## Implementation plan

1. Unblock: Birko `b86c7e41` carries the fix; DraCode builds against it.
2. Add `WriteFileWithoutContentTests`: a scripted Kobold run calls `write_file` with only `file_path`; the next model
   call's tool result is the error and the file does not exist; a second case writes `""` and gets an empty file.
3. Prove it can fail: with Birko's check removed, the first case fails.

## Outcome

The fix is Birko's: since TASK-1100 (`b86c7e41`) `write_file` called without `content` answers "Error: content is
required" and writes nothing, while `""` still writes an empty file. KoboldLair takes that revision with no code change
(nothing here read the old "Warning: … already exists" text either). `WriteFileWithoutContentTests` runs it the way a
task does, through a Kobold's run on a scripted model: the model's next call carries the error and no file exists; an
explicit `""` gets "OK" and an empty file.

- **Proof:** against a copy of Birko with the content check removed, 1/2 failed:
  `A_write_without_content_is_an_error_and_writes_nothing`. `An_explicit_empty_content_still_writes_an_empty_file`
  passes either way: a contract pin, not evidence.
- **Rescoped:** the second criterion (`FileModificationValidator`'s write-time slack) was filed in Birko as TASK-1104 by
  that session, so it left this task rather than keep it blocked on a P4 feature.
- **Why a DraCode test for Birko's fix:** Birko's own tests cover the tool; this one covers that a Kobold is offered
  that tool, so a KoboldLair tool set that replaced `write_file` would show here.
## Progress log

- step 2 — picked; ranked above TASK-296 because its fix has landed upstream and only the pin is left; unblocked (the user's "continue" on TASK-318, Birko b86c7e41)
- step 3 — verified: rescoped: the validator slack moved to Birko TASK-1104; the write_file fix is in b86c7e41
- step 3b — plan present: 2026-12-19; used as the brief
- step 4 — layer: upstream: Birko TASK-1100, landed (b86c7e41); local: the pin
- step 5 — tests in DraCode.KoboldLair.Tests/Agents/WriteFileWithoutContentTests.cs; no production change
- step 6 — Birko check removed (scratch copy): 1/2 failed; fix-dependent = A_write_without_content_is_an_error_and_writes_nothing; contract pin = An_explicit_empty_content_still_writes_an_empty_file
- step 7 — no usable spec map — run `/specs init` to bootstrap the spec layer
- step 8 — handed to /tasks close --unattended; outcome in status:, commit in git log
