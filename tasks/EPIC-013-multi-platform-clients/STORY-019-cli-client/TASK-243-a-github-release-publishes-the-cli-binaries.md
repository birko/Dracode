---
id: TASK-243
parent: STORY-019
feature: FEATURE-022
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-01
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: [TASK-050]
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# A GitHub release publishes the CLI binaries

## Context

FEATURE-022 D5, approved by the owner on 2026-12-01: the first release distributes `dotnet publish` artifacts on a
GitHub release; package managers come later. TASK-050 adds the single-file publish profiles; this task makes a tag
produce the release.

## Acceptance criteria

- [ ] Pushing a version tag runs a GitHub Actions workflow that publishes the single-file `koboldlair` binary for
      win-x64, linux-x64, osx-arm64 and osx-x64 and attaches them to a GitHub release for that tag
- [ ] The release notes name the version and list the binaries

## Out of scope

- Chocolatey, Homebrew, Scoop (FEATURE-022, follow-up)

## Human test plan

- [ ] Push a test tag: the release appears with four binaries; the win-x64 one runs `--version` and prints the tag

## Implementation plan

_Populated by `/tasks plan TASK-243` — leave empty until then._
