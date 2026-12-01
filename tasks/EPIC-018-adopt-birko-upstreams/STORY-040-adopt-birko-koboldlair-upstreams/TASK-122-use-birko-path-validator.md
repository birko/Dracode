---
id: TASK-122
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

# Replace ExternalPathValidator with Birko's PathValidator / PathHelper.IsPathSafe

## Context

`DraCode.KoboldLair/Validation/ExternalPathValidator.cs` (32) checks for traversal with `Contains("..")`. Birko.Helpers
already ships `PathValidator` and `PathHelper.IsPathSafe(…, allowedExternalPaths)`, which resolve the full path. The
string check misses absolute paths and symlinked escapes and rejects legitimate names like `a..b`.

Found in the 2026-10-08 KoboldLair review. No framework change needed.

## Acceptance criteria

- [x] Callers use the Birko helpers; `ExternalPathValidator` deleted
- [x] Tests: `..` traversal, absolute path outside the allowed roots, an allowed external path, a name containing `..`

## Human test plan

N/A — covered by tests.

## Implementation plan

What was found first: `ExternalPathValidator` had no callers, so its `Contains("..")` check never ran; agents' file
access already goes through Birko's `PathHelper.IsPathSafe`, which compares full paths. The real gap was in granting a
path: Dragon's `addExternalPath` resolved the path (`Path.GetFullPath`) before checking it was rooted, which a resolved
path always is, so a relative path was granted against the server's working directory; and when the callback did
refuse, `manage_external_paths` still answered "granted".

Decided with the owner 2026-12-01: a granted path must be absolute, is stored resolved, and is never a filesystem root;
the symlink gap in Birko's check goes to the framework session.

1. Red: `ExternalPathRuleTests`: relative paths (`secrets`, `../secrets`, `.`) refused with nothing stored; on Windows,
   drive-relative (`C:shared`) and root-relative (`\shared`) refused; a root refused; an absolute path through `..`
   stored resolved; a name containing `..` allowed (these two already held); the tool reports a refusal; and, through
   Birko's `IsPathSafe`, a granted folder is reachable while a path outside it, a `..` out of the workspace and a
   sibling whose name starts like the grant are not.
2. `SqlProjectRepository.ResolveExternalPath`: `Path.IsPathFullyQualified` before resolving, then the resolved path
   without a trailing separator, refused when it is its own root. `AddAllowedExternalPathAsync` stores through it.
3. `DragonService`'s callback passes the path on (its check removed); the tool's error reply names the reason.
4. `ExternalPathValidator.cs` deleted.

## Notes

- **Tests:** 928 / 928 (+9; 6 red before the change).
- **Human test:** N/A as planned.
- Birko's `PathHelper.IsPathSafe` does not follow symlinks or junctions: a link inside a workspace pointing outside it
  passes. Reported to the framework session (2026-12-01) as a Birko task; DraCode needs no change once Birko resolves
  links.
