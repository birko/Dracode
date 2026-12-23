---
area: notifications-and-previews
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Api/NeedsYouEndpoints.cs
  - DraCode.KoboldLair.Server/Api/NotificationEndpoints.cs
  - DraCode.KoboldLair.Server/Jobs/PreviewReminderJob.cs
  - DraCode.KoboldLair.Server/Services/ProjectNotificationService.cs
  - DraCode.KoboldLair/Agents/Tools/NotificationsTool.cs
  - DraCode.KoboldLair/Agents/Tools/PreviewTool.cs
  - DraCode.KoboldLair/Models/Projects/ProjectPreview.cs
  - DraCode.KoboldLair/Services/PreviewService.cs
shaped-by: [FEATURE-026, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Notifications and public previews

## Purpose

Two ways a project reaches people outside its own workspace. Notifications tell a project's owner what happened (a finished feature, a completed project, a verification that gave up, a decision to make); the web bell, the homepage's "Needs you" list and Dragon all read them. Public previews publish a project's built static files at their own address, which anyone with the link can open, and remind the owner that they are still public. Drake, project verification, the decision cards, the web client and Dragon depend on this area.

## Requirements

### Requirement: A notification is stored before it is announced

The system SHALL store each new notification, unread, with a new id, its type, message, metadata and UTC creation time in the project's `notifications.json`, and only then announce it to live listeners. A failure in a listener does not undo the stored notification.

#### Scenario: New notification

- **Given** a project named `My Shop`
- **When** a `project_complete` notification is raised for it
- **Then** it is written to `{ProjectsPath}/my-shop/notifications.json` with no read time, and listeners are told

#### Scenario: A listener fails

- **Given** a live listener that throws
- **When** a notification is raised
- **Then** the notification stays stored and unread, and a warning is logged

### Requirement: Notifications survive a restart

The system SHALL load a project's saved notifications the first time they are needed after a start, before adding a new one, so older unread ones are kept.

#### Scenario: First notification after a restart

- **Given** a saved file with two unread notifications and a freshly started server
- **When** a third is raised for the project
- **Then** the project has three unread notifications and the file holds all three

### Requirement: Notification file location comes from the project's name

The system SHALL keep a project's notifications in a folder under the projects path named after the project: lower case, with spaces, `/` and `\` replaced by `-`. The folder is created when missing.

#### Scenario: Name with a space

- **Given** a project named `My Shop`
- **When** its notifications are saved
- **Then** they go to the folder `my-shop`

### Requirement: File trouble never fails the caller

The system SHALL log a warning and go on when a notifications file cannot be written or read. After a failed write the notification is still available until the server stops; an unreadable file counts as no notifications.

#### Scenario: Unreadable file

- **Given** a `notifications.json` that is not valid JSON
- **When** the project's notifications are first asked for
- **Then** the list is empty and a warning is logged

#### Scenario: Unreadable file, then a new notification

- **Given** that same file
- **When** a new notification is raised
- **Then** the file is overwritten with only the new one

### Requirement: Reading keeps a notification

The system SHALL mark a read notification with the time it was read and keep it in the list, rather than delete it. A notification already read keeps its first read time.

#### Scenario: Read twice

- **Given** a notification read at 10:00
- **When** it is marked as read again at 11:00
- **Then** it is still listed, with the read time 10:00

### Requirement: Only the newest 50 read notifications are kept

The system SHALL keep at most 50 read notifications per project, the most recently read ones, dropping the rest whenever notifications are marked as read. Unread ones are never dropped.

#### Scenario: The 51st read

- **Given** a project with 50 read and 3 unread notifications
- **When** one of the unread is read
- **Then** 50 read and 2 unread remain, and the one read longest ago is gone

### Requirement: Notifications are written again at shutdown

The system SHALL write every non-empty notification list it holds in memory to its file when the server stops gracefully.

#### Scenario: An earlier write failed

- **Given** a notification whose write to disk failed
- **When** the server stops gracefully and the folder can be written
- **Then** the notification is in the file

### Requirement: Memory outlives a deleted file

The system SHALL keep serving a project's notifications from memory once loaded. Removing `notifications.json`, by a project reset or a project's deletion, does not clear them, and the next save writes them back.

#### Scenario: Project reset

- **Given** a project with two loaded unread notifications
- **When** a reset deletes its `notifications.json`
- **Then** both are still listed, and the file returns with them on the next save or at shutdown

### Requirement: Project completion notification

The system SHALL offer a `project_complete` notification with the message `All features for project "<name>" are complete! Review branches and merge when ready.`

#### Scenario: All tasks done

- **Given** a running project whose every task file is readable
- **When** its last task is found done and the project moves to awaiting verification
- **Then** a `project_complete` notification is raised under the project's name

### Requirement: Feature branch notification

The system SHALL offer a `feature_branch_ready` notification with the message ``Feature "<feature>" is complete! Branch `<branch>` is ready for merge into main.`` and the metadata `featureName` and `branchName`.

#### Scenario: Raised for a project by name

- **Given** a notification for project `Shop`, feature `Checkout`, branch `feature/checkout`
- **When** it is raised
- **Then** it is unread in `Shop`'s list, with both metadata values set

### Requirement: Finished features raise no notification

The system SHALL raise `feature_branch_ready` when Wyvern reports a feature newly completed, but Drake asks by its tasks' own ids while Wyvern knows a feature's tasks by the ids of the analysis (`api-1`). The two never match, so a pipeline run raises none. One raised would be filed under the project's id, where the lists, which look projects up by name, do not find it.

#### Scenario: A feature finishes in a run

- **Given** a project `Shop` and a feature with a branch whose last task is done
- **When** Drake updates the feature's status
- **Then** the feature is not marked Completed, and neither the bell nor "Needs you" shows a notification for it

### Requirement: Listing notifications over REST

The system SHALL return on `GET /api/v1/notifications` the notifications of the caller's own projects, unread first and newest first within each group, each with `id`, `projectId`, `projectName`, `type`, `message`, `metadata`, `createdAt`, `read` and `readAt`. It requires the `view_own` permission.

#### Scenario: Read and unread mixed

- **Given** an unread notification from Monday and a read one from Tuesday
- **When** the owner lists notifications
- **Then** Monday's comes first with `read: false`, then Tuesday's with `read: true`

### Requirement: Every project's notifications for an admin

The system SHALL list every project's notifications when a caller who may see all projects passes `?scope=all`. Without it, an admin with an identity gets only their own projects' notifications; the parameter changes nothing for others.

#### Scenario: Admin asks for all

- **Given** an admin and another person's project with one notification
- **When** the admin calls `GET /api/v1/notifications?scope=all`
- **Then** that notification is in the answer

#### Scenario: Ordinary user asks for all

- **Given** a user without `view_all`
- **When** they pass `?scope=all`
- **Then** they get only their own projects' notifications

### Requirement: Marking one as read over REST

The system SHALL mark a notification as read on `POST /api/v1/notifications/{id}/read` and return it with `read: true` and its `readAt`. An unknown id, or a notification of a project the caller cannot see, is answered 404. An admin may mark any project's.

#### Scenario: Own notification

- **Given** an unread notification of the caller's project
- **When** they post to its read address
- **Then** the answer is 200 with `read: true`

#### Scenario: Another owner's notification

- **Given** a notification of another person's project
- **When** a user without `view_all` posts to its read address
- **Then** the answer is 404 and it stays unread

### Requirement: The Needs you list

The system SHALL return on `GET /api/v1/needs-you` one list, newest first, of what waits on the caller across their projects, each item with `id`, `kind`, `projectId`, `projectName`, `title` and `createdAt`. The kinds are `decision`, `agent_answer`, `failed_task`, `blocked_task`, `merge_ready` and `verification_failed`. It requires `view_own`.

#### Scenario: Items from two projects

- **Given** a failed task in one project and a newer open decision in another, both the caller's
- **When** they call `GET /api/v1/needs-you`
- **Then** both are returned, the decision first

### Requirement: Scope of the Needs you list

The system SHALL limit the list to the caller's own projects, or every project for an admin passing `?scope=all`. `?projectId=` narrows it to one project the caller can see, and is answered 404 for any other.

#### Scenario: One project

- **Given** a caller with two projects
- **When** they pass one project's id
- **Then** only that project's items are returned

#### Scenario: Another owner's project

- **Given** a user without `view_all`
- **When** they pass the id of another person's project
- **Then** the answer is 404

### Requirement: Open decisions in Needs you

The system SHALL list each unresolved decision as `decision`, titled with its question, read from the stored decisions rather than from notifications. Reading a decision's notification does not remove the item; resolving the decision does.

#### Scenario: Notification read, question open

- **Given** an open decision whose notification was marked as read
- **When** the list is asked for
- **Then** the decision is still there

### Requirement: Agent answers in Needs you

The system SHALL list as `agent_answer` each decision an agent answered instead of the person, until the person has reviewed it. The title names who answered, the question and the answer, and the item is dated when it was answered.

#### Scenario: Dragon answered

- **Given** a question Dragon answered with `SQLite`, not yet reviewed
- **When** the list is asked for
- **Then** an item reads `Dragon answered: <question> → SQLite`

### Requirement: Failed and blocked tasks in Needs you

The system SHALL list each failed task as `failed_task` and each task blocked by a failed dependency as `blocked_task`, dated by its last change. The title is the task text's first non-empty line, without heading marks, a leading `- ` or `* `, or `**`.

#### Scenario: Title of a failed task

- **Given** a failed task whose text begins `- **[api-1] Add login**`
- **When** the list is asked for
- **Then** a `failed_task` item is titled `[api-1] Add login`

### Requirement: Notification items in Needs you

The system SHALL list a project's unread `feature_branch_ready` notifications as `merge_ready` and its unread `verification_failed` notifications as `verification_failed`, titled with their message. They leave the list once read; no other notification type is listed.

#### Scenario: Verification gave up

- **Given** an unread `verification_failed` notification
- **When** the person marks it as read
- **Then** it is no longer in Needs you

### Requirement: Viewing notifications from the chat

The system SHALL give Dragon's council a `view_notifications` tool: `list` shows how many unread notifications each project has, `project` shows one project's unread ones, newest first, with type, time, message, metadata and id. Read notifications are not shown.

#### Scenario: Nothing unread

- **Given** no unread notification in any project
- **When** `list` is used
- **Then** the reply is `No pending notifications across any project.`

#### Scenario: Project missing

- **Given** any state
- **When** `project` is used without naming a project
- **Then** the reply is `Error: 'project' parameter is required.`

### Requirement: The chat's notifications are not limited to the owner

The system SHALL answer `view_notifications` for every project on the server, whoever is chatting: `list` counts all owners' projects, and `project`, `dismiss` and `dismiss_all` act on any project named.

#### Scenario: Another person's project

- **Given** a user without `view_all` and another person's project with two unread notifications
- **When** the user's chat runs `list`
- **Then** that project appears with the count 2

### Requirement: Dismissing notifications from the chat

The system SHALL mark the notifications named in `notification_ids` as read on `dismiss`, and all of a project's on `dismiss_all`. `dismiss` without any id is refused. Its reply counts the ids given, whether or not each one matched.

#### Scenario: Dismiss all

- **Given** a project with three unread notifications
- **When** `dismiss_all` is used for it
- **Then** all three are read

#### Scenario: No ids

- **Given** a project with unread notifications
- **When** `dismiss` is used without `notification_ids`
- **Then** the reply is an error saying they are required, and nothing is marked

### Requirement: Previews are off until configured

The system SHALL publish nothing until both `KoboldLair:Previews:Path` and `KoboldLair:Previews:Domain` are set. A publish before that is refused as not configured.

#### Scenario: Only the path is set

- **Given** a server with `Previews:Path` set and no `Previews:Domain`
- **When** a person publishes
- **Then** nothing is copied, and REST answers 409 with an error naming both settings

### Requirement: Which folder is published

The system SHALL publish the folder asked for, relative to the project's workspace (an imported project's source folder); when none is given, the folder published last; on a first publish, the first of `dist`, `build` and `public` that holds `index.html`, else the workspace itself when it holds one.

#### Scenario: First publish

- **Given** an unpublished project with `index.html` in both `build` and the workspace
- **When** it is published without naming a folder
- **Then** `build` is published

#### Scenario: Nothing to suggest

- **Given** an unpublished project with no `index.html` in any of those places
- **When** it is published without naming a folder
- **Then** the publish is refused, asking to name the folder

### Requirement: Refused preview folders

The system SHALL refuse to publish a folder that lies outside the workspace, does not exist, is itself a link, or holds no `index.html`. A refusal leaves the current preview as it was.

#### Scenario: Outside the workspace

- **Given** a published project
- **When** a publish names the folder `../secrets`
- **Then** it is refused as outside the project's workspace and the published preview is unchanged

#### Scenario: No index.html

- **Given** a folder `docs` without `index.html`
- **When** it is published
- **Then** the publish is refused, saying there is nothing to open

### Requirement: What a preview leaves out

The system SHALL copy, from the folder and its subfolders, only entries that are not links (symlinks, junctions) and whose name does not start with a dot. What was left out is listed in the publish result.

#### Scenario: Hidden file and link

- **Given** a folder with `index.html`, `.env` and a link `data`
- **When** it is published
- **Then** one file is published and the message ends `left out: ` with `.env` and `data`

### Requirement: Preview size limits

The system SHALL refuse a publish of more than `Previews:MaxFiles` files (default 5,000) or more than `Previews:MaxBytes` bytes (default 104,857,600, 100 MB). Files left out do not count. Nothing is copied in part.

#### Scenario: Too many files

- **Given** the default limits and a folder with 5,001 files
- **When** it is published
- **Then** the publish is refused, naming the count and the limit, and nothing is copied

### Requirement: Preview address

The system SHALL publish a project at `https://<name>.<Previews:Domain>/`. The name is the project's name in lower-case letters and digits joined by single dashes, at most 40 characters (`preview` when none are left), then a dash and six random characters.

#### Scenario: First publish

- **Given** a project `My Shop!` and the domain `previews.example`
- **When** it is first published
- **Then** its address is `https://my-shop-` followed by six random letters or digits, then `.previews.example/`

### Requirement: The address lasts until Unpublish

The system SHALL keep a preview's address across republishes, also when another folder is published. After an unpublish the next publish gets a new address.

#### Scenario: Republish

- **Given** a published project
- **When** it is published again from another folder
- **Then** the address is the same

#### Scenario: After an unpublish

- **Given** a project that was unpublished
- **When** it is published
- **Then** its address has a newly drawn random ending

### Requirement: A republish replaces the whole preview

The system SHALL copy a publish to a separate staging folder under `Previews:Path` first, and only when the copy is complete remove the old preview folder and move the new one into its place. Files no longer in the source are gone afterwards.

#### Scenario: A file was removed

- **Given** a preview holding `old.js`, since deleted from the source folder
- **When** the project is published again
- **Then** the preview no longer holds `old.js`

### Requirement: What a publish records

The system SHALL store with the project the preview's name, source folder, publish time, file count, size and next reminder, `Previews:ReminderDays` (default 30) after the publish. These are kept across a restart.

#### Scenario: Status after a publish

- **Given** a project published from `dist`
- **When** the `preview` tool's `status` is used
- **Then** the reply gives the address, `dist`, the publish time, the file count and size, and the next reminder

### Requirement: Unpublishing

The system SHALL delete the preview's folder and clear the project's preview record on an unpublish. Unpublishing a project that has no preview changes nothing and is no error. Deleting a project takes its preview down the same way.

#### Scenario: Take it down

- **Given** a published project
- **When** it is unpublished
- **Then** its folder under `Previews:Path` is gone and the project reads as not published

### Requirement: Reminder that a preview is public

The system SHALL check every hour for previews whose reminder is due and raise one `preview_reminder` notification on each such project, naming the address and how to keep or unpublish it. It is not repeated until the preview is kept or published again.

#### Scenario: 30 days on

- **Given** a preview published 30 days ago with the default settings
- **When** the hourly check runs, and runs again an hour later
- **Then** the project has exactly one `preview_reminder`, with `projectId` and `url` in its metadata

### Requirement: A preview never expires

The system SHALL leave a preview published when its reminder is ignored.

#### Scenario: Reminder ignored

- **Given** a preview whose reminder was raised
- **When** nobody answers it
- **Then** the preview's files and address stay

### Requirement: Keeping a preview

The system SHALL set the next reminder `Previews:ReminderDays` (default 30) from now when a preview is kept, without copying anything. Keeping an unpublished project changes nothing and is reported as not published.

#### Scenario: Keep after a reminder

- **Given** a preview already reminded about
- **When** it is kept
- **Then** its next reminder is 30 days from now and its files are unchanged

### Requirement: Previews from the chat

The system SHALL offer a `preview` tool with the actions `status`, `publish` (optionally naming a `folder`), `unpublish` and `keep` for a project given by name or id. Only the caller's visible projects are reachable; any other is answered as not found.

#### Scenario: Refused publish

- **Given** the caller's project with no `index.html`
- **When** `publish` is used
- **Then** the reply starts `Not published:` and gives the reason

#### Scenario: Another person's project

- **Given** a project the caller cannot see
- **When** any action names it
- **Then** the reply is `Project '<name>' not found.` and nothing changes
