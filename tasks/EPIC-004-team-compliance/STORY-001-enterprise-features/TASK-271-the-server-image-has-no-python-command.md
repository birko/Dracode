---
id: TASK-271
parent: STORY-001
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: done
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-14
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: [TASK-253]
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: []
pr: null
github-issue: null
jira-key: null
---

# The server image has no `python` command

## Context

Found in TASK-270's Linux live run (2026-12-14). After a task wrote `hello.py`, the post-task verification step
(written by the model in Wyrm's recommendations) ran `python hello.py` and failed with `sh: 1: python: not found`,
exit 127. The task stayed Done, because a post-task verification failure is only logged.

`Dockerfile.koboldlair-server` installs `python3 python3-pip python3-venv` on the .NET SDK image (Ubuntu), which
provides `python3` but no `python`. Models write `python …` (and `pip …`) as often as `python3 …`. So on godzilla
(TASK-253) and in every container run:
- a post-task verification step written with `python` fails and its errors are logged for nothing;
- a project verification step (`WyvernVerificationService`) written that way is read as "its command cannot run
  here" (exit 127, TASK-263), so the check gives up and the project goes to Failed with a "Gave up" section;
- a Kobold's `run_command python …` fails, and the Kobold spends turns finding `python3`.

On Windows, and on a developer's Linux with `python-is-python3`, `python` exists, so this shows only in the image.

## Acceptance criteria

- [x] In the server image, `python` and `pip` run Python 3's (for example the `python-is-python3` package, or links
      made in the Dockerfile), for the `app` user and inside the bubblewrap sandbox.
- [x] `python3` keeps working as before.
- [x] The image builds (`image.yml` or a local `docker build`), and its size grows by no more than the package.

## Out of scope

- Telling Wyrm or Kobolds to write `python3`: a model's habit is not something to fight in prompts while the image
  can simply provide the command.
- Other tools a model may expect (`node` and `npm` are already there; anything else goes through
  `EXTRA_APT_PACKAGES`).

## Human test plan

- [x] Build the server image and run `docker run --rm --user 1000:1000 <image> sh -c 'python --version; pip --version; python3 --version'`.
      Expected: all three answer, `python` and `python3` with the same Python 3 version.
- [x] A live run in the container as in TASK-270 (one task writing and running a Python file). Expected: the
      post-task verification step written `python …` passes, and no "python: not found" in the log.

## Implementation plan

1. Add `python-is-python3` to the server image's `apt-get install` line in `Dockerfile.koboldlair-server`
   (it provides `python`; check whether `pip` needs its own link and add one if so).
2. Rebuild the image locally and run the first human test step.
3. Note it in CLAUDE.md's Containers section ("the server … with Node 22 and Python 3": `python` included).

## Notes

- 2026-12-14: `python-is-python3` (15 KB: links `python` and `pydoc`) on the image's Ubuntu 24.04; `pip` was already
  there from `python3-pip`. Local `docker build` with the framework and web contexts: 1.76 GB, as before. As `app`:
  `python`, `pip` and `python3` answer (Python 3.12.3, pip 24.0); `python` runs under bubblewrap.
- **Live, from this image** (scratch data of TASK-270's run, uid 1000, seccomp and AppArmor unconfined, pi-zai): the
  project `python-command`, one task whose specification says to verify with `python`. The Kobold's
  `run_command python check.py` printed "python works for TASK-271", the task was Done and committed, and the
  project's verification Passed; no "not found" in the log.
