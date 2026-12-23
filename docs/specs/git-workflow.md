---
area: git-workflow
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/GitEndpoints.cs
  - DraCode.KoboldLair/Models/Git/BranchReview.cs
  - DraCode.KoboldLair/Orchestrators/WorktreeManager.cs
  - DraCode.KoboldLair/Services/ProjectGit.cs
shaped-by: [FEATURE-026, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Project git workflow

## Purpose

KoboldLair keeps each project's code in a git repository. Every feature gets its own branch, agents work on that branch in a separate worktree, and a person reviews the branch and merges it into `main`. This capability covers the feature worktrees, the identity of commits, the git answers other parts act on, and the REST routes behind the workspace's Git tab. Task execution, the verify gate, the changelog and the notifications depend on it.

## Requirements

### Requirement: Repository location

The system SHALL run a project's git operations in the source folder for an imported project whose source folder exists, and otherwise in the project's own KoboldLair folder.

#### Scenario: Imported project

- **Given** a project with metadata `IsExistingProject` = `true` and `SourcePath` naming an existing folder
- **When** a task's worktree is prepared or the branches are listed
- **Then** git runs in that source folder

#### Scenario: Source folder is gone

- **Given** an imported project whose `SourcePath` no longer exists
- **When** a task's worktree is prepared
- **Then** the folder above the project's `tasks/` folder is used instead

### Requirement: New repositories start on main

The system SHALL create a project repository on the branch `main`, and SHALL leave a folder git already sees as part of a repository unchanged.

#### Scenario: Fresh folder

- **Given** a project folder that is in no git repository, on a machine with git
- **When** the repository is initialised
- **Then** the folder holds a repository whose branch is `main`

### Requirement: Feature branch names

The system SHALL name a feature's branch `feature/<first 8 characters of the feature id>-<name>`, where the name is lowercase, every run of characters other than `a-z` and `0-9` becomes one `-`, and it is at most 50 characters long.

#### Scenario: Name with spaces and signs

- **Given** a feature with id `abcd1234-5678` and name `User Login (v2)`
- **When** its branch name is made
- **Then** it is `feature/abcd1234-user-login-v2`

### Requirement: Task runs use the feature's worktree

The system SHALL run a task that belongs to a feature with a branch in a git worktree of that branch, at `.worktrees/<branch name with "/" as "-", cut to 50 characters>` under the repository, with the Kobold working in the `workspace` folder inside it.

#### Scenario: Task of a feature

- **Given** a task whose feature has the branch `feature/abcd1234-login`
- **When** the task is started
- **Then** its Kobold works in `.worktrees/feature-abcd1234-login/workspace`
- **And** what the main checkout has checked out does not change

### Requirement: Finding a task's feature branch

The system SHALL take a task's branch from the feature its feature id names, first in the project's features file and then in the loaded analysis. If that gives no branch, it SHALL look for an analysis task whose description contains, or is contained in, the task's text and use that task's feature.

#### Scenario: Features file

- **Given** a task with feature id `f1` and a features file giving `f1` the branch `feature/f1-store`
- **When** the task is started
- **Then** the worktree is for `feature/f1-store`

#### Scenario: Task with no feature id

- **Given** a task without a feature id whose text contains the description of an analysis task linked to a feature with a branch
- **When** the task is started
- **Then** that feature's branch is used

### Requirement: Runs without a worktree

The system SHALL run a task in the project's normal workspace when git is not installed, the project folder is not a repository, no feature branch is found, or git refuses to create the worktree. The task is not failed for it.

#### Scenario: No feature branch

- **Given** a task that belongs to no feature
- **When** it is started
- **Then** no worktree is made and the Kobold works in the project's workspace

#### Scenario: Branch missing from the repository

- **Given** a feature whose recorded branch does not exist in the repository
- **When** one of its tasks is started
- **Then** a warning is logged and the task runs in the project's workspace

### Requirement: Worktrees are shared and reused

The system SHALL use one worktree per feature branch: a run finding a usable worktree at the branch's path works in it, with the files already there.

#### Scenario: Next run continues on earlier files

- **Given** a feature worktree kept with an uncommitted `store.js`
- **When** the feature's next task run starts
- **Then** it gets the same worktree and `store.js` is still there

### Requirement: Clean worktrees are removed after a run

The system SHALL remove a feature's worktree when a run using it ends and no reason to keep it applies. The branch and its commits stay.

#### Scenario: Committed run

- **Given** a run that committed its work and left the worktree without changes, and no other run using it
- **When** the run ends
- **Then** the worktree folder is gone and the branch holds the commit

### Requirement: Worktrees with uncommitted work are kept

The system SHALL keep a worktree at a run's end while it holds modified, staged or untracked files, whatever the task's outcome, and also when git cannot tell whether it does.

#### Scenario: Run stopped by a shutdown

- **Given** a run cancelled mid-task that wrote `workspace/store.js` and committed nothing
- **When** the run ends
- **Then** the worktree and the file are kept

#### Scenario: Status cannot be read

- **Given** a worktree folder in which `git status` fails
- **When** a run using it ends
- **Then** the worktree is kept

### Requirement: Worktrees are kept after a failed commit

The system SHALL keep a feature's worktree at a run's end when the task's commit is recorded as failed, so a person can recover the work.

#### Scenario: Commit failed

- **Given** a task flagged with a failed commit
- **When** its run ends
- **Then** the worktree stays, even if nothing in it is uncommitted

### Requirement: Worktrees are kept while a decision is open

The system SHALL keep a feature's worktree at a run's end when the task waits on a person, whether for an answer or in Verify for a review.

#### Scenario: Task parked on a question

- **Given** a task whose Kobold asked a person a question
- **When** its run ends
- **Then** the worktree stays for the run that resumes the task

### Requirement: Worktrees in use are kept

The system SHALL keep a worktree at a run's end while another run of the same Drake (the same task area) is using it. Runs of other areas are not counted.

#### Scenario: Two tasks of one feature

- **Given** two runs of one area in the same feature worktree
- **When** the first ends with nothing uncommitted
- **Then** the worktree stays, and it is removed when the second ends clean

### Requirement: Stale worktree records are pruned at startup

The system SHALL, at every server start, make each project's repository forget worktrees whose folder no longer exists. A project for which this fails does not stop the start.

#### Scenario: Worktree folder deleted while the server was down

- **Given** a repository that still lists a worktree whose folder is gone
- **When** the server starts
- **Then** the record is gone and existing worktrees are untouched

### Requirement: Commit identity

The system SHALL make every commit and merge with committer `KoboldLair <koboldlair@koboldlair.local>`, over any git identity set on the machine or in the repository.

#### Scenario: Machine without a git identity

- **Given** a server user with no `user.name` or `user.email`
- **When** an agent's work is committed
- **Then** the commit succeeds with KoboldLair as committer

### Requirement: Commit author

The system SHALL record the name given for a commit as its author, `KoboldLair` when none is given, with an address made from the name in lowercase, each character other than `a-z`, `0-9` and `-` replaced by `-`, at `koboldlair.local`.

#### Scenario: Kobold's commit

- **Given** work committed for the author `Kobold-coding`
- **When** the commit is read
- **Then** its author is `Kobold-coding <kobold-coding@koboldlair.local>`

### Requirement: Commit outcomes

The system SHALL answer a commit with one of three outcomes: committed, no changes (nothing was staged, so no commit is made), or failed (git refused; the error is logged).

#### Scenario: Nothing staged

- **Given** a repository with no staged change
- **When** a commit is asked for
- **Then** the outcome is "no changes" and HEAD does not move

### Requirement: Committing named files

The system SHALL, when asked to commit a list of files, stage only those files and then commit everything that is staged. An empty list makes no commit.

#### Scenario: Other local changes

- **Given** a repository with an unstaged edit in `app.js`
- **When** only `CHANGELOG.md` is committed
- **Then** the commit holds `CHANGELOG.md` and the edit in `app.js` stays uncommitted

#### Scenario: Something was already staged

- **Given** a repository in which `app.js` was staged earlier
- **When** only `CHANGELOG.md` is committed
- **Then** the commit holds both files

### Requirement: One changing git operation at a time

The system SHALL run git operations that change a repository (staging, commits, branch, worktree and merge operations) one at a time per folder path within the server, and SHALL stop any git command after 2 minutes. Git never waits for typed input.

#### Scenario: Two merges at once

- **Given** two merge requests for the same project arriving together
- **When** both are handled
- **Then** the second merge starts only after the first has finished

### Requirement: Git routes require sign-in

The system SHALL offer the git routes under `/api/v1` only when JWT sign-in is enabled, and SHALL require the `view_own` permission to read and `manage_projects` to merge.

#### Scenario: Reader tries to merge

- **Given** the project's owner with a token holding only `view_own`
- **When** they call `POST /api/v1/projects/{id}/git/branches/{name}/merge`
- **Then** the answer is 403 and nothing is merged

### Requirement: Projects of others read as missing

The system SHALL answer 404 on every git route for an unknown project, a project whose folder cannot be found, and a project of another owner, unless the caller may view all projects.

#### Scenario: Another owner's project

- **Given** a project owned by someone else
- **When** a user without the view-all right lists its branches
- **Then** the answer is 404

#### Scenario: Admin

- **Given** the same project
- **When** an admin lists its branches
- **Then** the answer is 200 with the branches

### Requirement: Branch list

The system SHALL answer `GET /api/v1/projects/{id}/git/branches` with every local branch except `main`, newest commit first, each with the commits it is ahead of and behind `main` and its last commit's 7-character hash, subject and date (UTC).

#### Scenario: One feature branch

- **Given** a branch with two commits `main` lacks, while `main` has one commit the branch lacks
- **When** the branches are listed
- **Then** the branch shows `ahead` 2 and `behind` 1, and `baseBranch` is `main`

#### Scenario: Not a repository

- **Given** a project whose folder is not a git repository
- **When** the branches are listed
- **Then** the answer is 200 with `repository` false and an empty list

### Requirement: Branches show their feature

The system SHALL give a branch named `feature/<id>-<name>` its `featureId` and a `featureName` with the dashes shown as spaces, both read from the branch name. Any other branch has neither.

#### Scenario: Feature branch

- **Given** the branch `feature/abcd1234-user-login`
- **When** the branches are listed
- **Then** its `featureId` is `abcd1234` and its `featureName` is `user login`

### Requirement: Merge preview in the branch list

The system SHALL say for each listed branch whether it merges into `main` cleanly (`mergesCleanly`) and which files would conflict, without touching the working tree. When git cannot tell, as with git older than 2.38, `mergesCleanly` is null.

#### Scenario: Conflicting branch

- **Given** a branch and `main` that both changed the same line of `app.js`
- **When** the branches are listed
- **Then** the branch has `mergesCleanly` false and `conflicts` holding `app.js`
- **And** the checked-out branch and uncommitted files are as before

### Requirement: Branch diff by file

The system SHALL answer `GET /api/v1/projects/{id}/git/branches/{name}/diff` with the files the branch changed since it left `main`, each with its path, old path for a rename or copy, status (Added, Modified, Deleted, Renamed, Copied or Changed), added and deleted line counts, a binary flag and its patch. The branch name is URL-encoded.

#### Scenario: Main moved on

- **Given** a branch that added `login.js`, and a later commit on `main` changing `app.js`
- **When** the branch's diff is read
- **Then** it lists `login.js` as Added and nothing of the change made on `main`

#### Scenario: Unknown branch

- **Given** a name the repository has no branch for, or one git would not accept such as `--output=x`
- **When** its diff is read
- **Then** the answer is 404

### Requirement: Diff size limits

The system SHALL cut each file's patch at 20,000 characters and leave out a patch that would take the diff past 200,000 characters in all. Such files, and the diff as a whole, are marked `truncated`; the file entry and its line counts stay.

#### Scenario: Very long patch

- **Given** a branch with a file whose patch is 50,000 characters
- **When** its diff is read
- **Then** that file's patch holds the first 20,000 characters and `truncated` is true on the file and the diff

### Requirement: Merging a branch

The system SHALL, on `POST /api/v1/projects/{id}/git/branches/{name}/merge`, merge the branch into `main` with a merge commit, even where a fast-forward is possible, and answer 200 with `merged`, `branch`, `mergeCommit`, `deleted` and `changelog`. A different branch checked out before the merge is checked out again after it.

#### Scenario: Clean branch

- **Given** a branch that merges cleanly
- **When** the owner merges it
- **Then** `main` has a commit `Merge branch '<name>' into main` and the answer carries its SHA

#### Scenario: Unknown branch or main

- **Given** the name `main`, or a branch the repository does not have
- **When** a merge is asked for
- **Then** the answer is 404

### Requirement: Conflicting merges are refused

The system SHALL answer 409 with error `conflicts` and the conflicting files when a branch does not merge cleanly, and leave the repository, the branch and local changes as they were.

#### Scenario: Conflict in one file

- **Given** a branch conflicting with `main` in `app.js`
- **When** it is merged
- **Then** the answer is 409 with `conflicts` holding `app.js`, and `main` has no new commit

### Requirement: Merging beside local changes

The system SHALL merge while the working tree holds uncommitted changes the merge does not touch, and keep them uncommitted. When git refuses the merge, for instance because it would overwrite a local change, the answer is 409 with error `merge_failed`, git's message and an empty conflict list.

#### Scenario: Unrelated local change

- **Given** an uncommitted edit in `notes.txt` and a branch that does not change it
- **When** the branch is merged
- **Then** the merge succeeds and the edit is still there, uncommitted

#### Scenario: Local change would be overwritten

- **Given** an uncommitted edit in `app.js` and a branch that changes `app.js`
- **When** the branch is merged
- **Then** the answer is 409 `merge_failed`, nothing is merged and the edit is kept

### Requirement: Merged branches are deleted

The system SHALL delete a branch after merging it over REST, without force. When git refuses the deletion, the merge stands and the answer has `deleted` false.

#### Scenario: Branch no longer in use

- **Given** `main` checked out and a clean branch with no worktree
- **When** it is merged
- **Then** the branch is gone and `deleted` is true

#### Scenario: Branch still has a worktree

- **Given** a branch still checked out in a kept feature worktree
- **When** it is merged
- **Then** the answer is 200 with `merged` true and `deleted` false, and the branch remains

### Requirement: Merges are recorded in the changelog

The system SHALL, after a REST merge, have the feature that owns the branch recorded in the project's `CHANGELOG.md` and say in `changelog` whether an entry was written. No entry is written when the lifecycle layer is off, no feature owns the branch, or the repository is on a branch other than `main`; the merge stands.

#### Scenario: Feature branch with the layer on

- **Given** a project with the lifecycle layer on, on `main`, and a feature `Login` owning the branch
- **When** the branch is merged
- **Then** `CHANGELOG.md` names `Login` under Unreleased and `changelog` is true

#### Scenario: Branch of no feature

- **Given** a branch no feature owns
- **When** it is merged
- **Then** the answer is 200 with `changelog` false

### Requirement: Merging retires the ready notification

The system SHALL, after a REST merge, mark as read the unread `feature_branch_ready` notifications stored under the project's name whose branch is the merged one. Those of other branches stay unread.

#### Scenario: Two branches ready

- **Given** unread ready notifications for `feature/f1-login` and `feature/f2-greeting` under the project's name
- **When** `feature/f1-login` is merged
- **Then** only the notification for `feature/f2-greeting` is still unread
