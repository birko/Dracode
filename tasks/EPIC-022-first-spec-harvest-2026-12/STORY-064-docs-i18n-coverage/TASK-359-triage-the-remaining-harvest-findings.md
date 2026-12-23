---
id: TASK-359
parent: STORY-064
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: todo
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-23
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-1, SH-2, SH-3, SH-4, SH-5, SH-6, SH-7, SH-8, SH-9, SH-10, SH-11, SH-12, SH-13, SH-14, SH-15, SH-16, SH-17, SH-18, SH-19, SH-21, SH-22, SH-23, SH-24, SH-26, SH-27, SH-28, SH-29, SH-30, SH-31, SH-32, SH-33, SH-34, SH-35, SH-36, SH-37, SH-38, SH-39, SH-40, SH-41, SH-42, SH-43, SH-44, SH-45, SH-46, SH-47, SH-50, SH-51, SH-52, SH-53, SH-54, SH-55, SH-56, SH-58, SH-59, SH-60, SH-61, SH-62, SH-63, SH-64, SH-67, SH-68, SH-69, SH-70, SH-72, SH-73, SH-74, SH-75, SH-76, SH-77, SH-78, SH-79, SH-80, SH-81, SH-82, SH-83, SH-85, SH-86, SH-87, SH-88, SH-89, SH-90, SH-91, SH-92, SH-93, SH-94, SH-95, SH-97, SH-98, SH-99, SH-100, SH-101, SH-102, SH-103, SH-104, SH-105, SH-108, SH-109, SH-110, SH-111, SH-112, SH-113, SH-115, SH-116, SH-117, SH-118, SH-119, SH-120, SH-121, SH-122, SH-123, SH-124, SH-125, SH-127, SH-128, SH-129, SH-130, SH-131, SH-132, SH-133, SH-134, SH-136, SH-137, SH-138, SH-139, SH-140, SH-141, SH-142, SH-143, SH-144, SH-145, SH-146, SH-147, SH-148, SH-149, SH-150, SH-151, SH-152, SH-153, SH-154, SH-157, SH-158, SH-159, SH-160, SH-161, SH-162, SH-163, SH-164, SH-167, SH-168, SH-169, SH-170, SH-173, SH-174, SH-175, SH-176, SH-177, SH-179, SH-180, SH-181, SH-182, SH-183, SH-184, SH-185, SH-186, SH-187, SH-188, SH-189, SH-190, SH-193, SH-196, SH-197, SH-198, SH-200, SH-201, SH-202, SH-203, SH-204, SH-205, SH-206, SH-207, SH-208, SH-209, SH-210, SH-211, SH-212, SH-213, SH-214, SH-215, SH-216, SH-217, SH-219, SH-220, SH-222, SH-223, SH-224, SH-225, SH-226, SH-227, SH-228, SH-229, SH-231, SH-232, SH-233, SH-234, SH-235, SH-236, SH-237, SH-238]
pr: null
github-issue: null
jira-key: null
---

# Confirm or drop the harvest's remaining suspected bugs

## Context

The first spec harvest raised 238 suspected bugs; 30 are filed as TASK-342 – TASK-358. These 208 come from reading
only: nobody has confirmed them, and several repeat each other. Each has its file, line and evidence in
`docs/analysis/spec-harvest-2026-12-23.md`.

Start with the ones about access (SH-8, SH-22, SH-28, SH-32, SH-58, SH-75, SH-97, SH-146, SH-149, SH-164, SH-174,
SH-188, SH-196, SH-229) and lost data or work (SH-21, SH-23, SH-24, SH-53, SH-54, SH-55, SH-138, SH-139, SH-219).

## Acceptance criteria

- [ ] Every finding listed above is marked in the report as confirmed, a duplicate (of which one), or dropped with
      the reason
- [ ] Each confirmed one is in a task, grouped by root cause
- [ ] A spec requirement that turned out to be wrong is corrected through `/specs regen`

## Out of scope

- Fixing the bugs; each fix is its task's

## Human test plan

N/A — to be covered by automated tests; revise when the fix is planned.

## Implementation plan

_Populated by `/tasks plan TASK-359` — leave empty until then._
