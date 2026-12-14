---
id: TASK-270
parent: STORY-057
feature: null
status: done
priority: P1
assignee: agent
created: 2026-12-12
depends-on: []
blocks: [TASK-253]
findings: []
pr: 184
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
- [x] Tests; a live run in the Linux container whose task commits.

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
- **Live (2026-12-14, Linux):** this branch's server build (Birko `76472246`, which includes `dae2904c`) in the
  TASK-245 container (`dotnet/sdk:10.0` plus bubblewrap and python3, user 1000, `--init`, seccomp and AppArmor
  unconfined), with no git identity globally or in the repository. The project `commit-identity` on pi-zai, one task
  (write `hello.py`): Done, "Git commit successful", `763d38e` authored by `Kobold-python
  <kobold-python@koboldlair.local>` and committed by `KoboldLair <koboldlair@koboldlair.local>`. The 2026-12-12 run
  failed this commit with "Committer identity unknown".
- Seen on the way, not this task: the post-task verification step ran `python hello.py`, and the container (like the
  server image, which installs `python3` only) has no `python`: exit 127, logged, task kept Done.
