---
id: TASK-253
parent: STORY-001
feature: FEATURE-003
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: godzilla-deployer
created: 2026-12-05
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-008, TASK-023, TASK-026, TASK-027, TASK-028, TASK-165, TASK-167, TASK-245, TASK-246, TASK-255, TASK-271, TASK-275]
blocks: [TASK-248]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# Run KoboldLair on godzilla

## Context

Decided while grilling TASK-008 (2026-12-05): TASK-008 makes the images and a compose file, and running them on
godzilla (the TrueNAS homelab server, its stacks kept in `C:/Source/godzilla`) is a task of its own.

TASK-008 publishes `ghcr.io/birko/koboldlair-server` and `ghcr.io/birko/koboldlair-client`, tagged `:main` and
`:<sha>`. They are built on demand by the `Image` workflow. godzilla's `stacks.tsv` maps each stack to the workflow
that builds its image, and its deployer prepares a release that the user runs on the server.

**Order (decided with the user 2026-12-06):** the stack goes up after the plan's section 5, "Make the pipeline
trustworthy" (EPIC-014, EPIC-015): the decision-gate policy, escalation feedback, real spend in reflect, the re-plan
check, the LLM judge, the `pending_decisions` index, and the `run_command` and sandbox-mode boundaries. Those are the
dependencies above.

**From TASK-245 (2026-12-08).** Commands are bounded by bubblewrap only where user namespaces are allowed. Docker's
default seccomp refuses them, so compose ships with `security_opt` commented: commands get only a clean environment, and
the server warns at startup. Decide here for godzilla whether to let bubblewrap run: a custom seccomp profile allowing
only what bwrap needs, or `seccomp=unconfined` / `apparmor=unconfined`, weighed against the container's own isolation.

## Acceptance criteria

- [ ] A `koboldlair` stack in the godzilla repository, with its `stacks.tsv` row (repo `birko/Dracode`, workflow `Image`)
- [ ] The data volume (projects and `koboldlair.db` with its `-wal`/`-shm`) lives on the pool, with a backup directory
- [ ] Secrets (JWT secret, provider master key, GitHub sign-in) are set on the server, never in a repository
- [ ] The stack pins an image `:<sha>`, never `:main`
- [ ] Public addresses for the client and the server, with GitHub sign-in's callback and post-login URLs pointing at them

## Out of scope

- Previews on godzilla (TASK-248, which this unblocks)

## Human test plan

- [ ] On godzilla, sign in with GitHub, chat with Dragon, and see the project appear

## Implementation plan

_Populated by `/tasks plan TASK-253` — leave empty until then._
