---
id: TASK-270
parent: STORY-057
feature: null
status: in-progress
priority: P1
assignee: agent
created: 2026-12-12
depends-on: []
blocks: [TASK-253]
findings: []
pr: null
github-issue: null
jira-key: null
---

# Commits need a committer identity

## Context

Found in TASK-245's Linux live run (2026-12-12): the server ran as a user with no git configuration, as the server
image's `app` user does, and the task's commit failed with "Committer identity unknown" (exit 128), so Drake demoted
the finished task to Failed ("code is staged but uncommitted"). Birko's `GitService.CommitAsync` passes only
`--author=…`; git takes the committer from `user.name` / `user.email`, which a developer's machine has and the image
has not. On godzilla (TASK-253) every Kobold commit would fail.

## Acceptance criteria

- [x] A commit by KoboldLair succeeds for a user with no git configuration, with KoboldLair's identity as committer
      (the Kobold's as author, as now).
- [x] A configured identity is not overridden where the person set one, or the choice is recorded.
- [ ] Tests; a live run in the Linux container whose task commits. (Tests done; the live run is still to do.)

## Implementation plan

1. Birko first: ask the Birko session for a committer identity in `GitService` (`GitServiceOptions` committer name and
   email, passed as `-c user.name=… -c user.email=…` or `GIT_COMMITTER_*` for the commit).
2. DraCode: set KoboldLair's committer through the options `ProjectGit` builds.

## Notes

- 2026-12-14: Birko TASK-1091 (Framework `dae2904c`) added `GitServiceOptions.CommitterName` / `CommitterEmail`
  (else the author pair), passed as `-c user.name=… -c user.email=…` on every commit and `--no-ff` merge. The person's
  choice: the identity applies **always** when configured, over any git configuration on the machine or in the
  repository. Birko verified a commit and a merge in a Linux container with no git identity.
- DraCode: `ProjectGit.ServerOptions()` (KoboldLair, `koboldlair@koboldlair.local` as committer) is what
  `Program.cs` builds its `GitService` from; the author stays `ProjectGit.Author(...)`, the Kobold's.
  `ProjectGitCommitterTests`: the options, and a commit in a repository configured as someone else has the Kobold as
  author and KoboldLair as committer.
