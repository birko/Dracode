---
area: web-client
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Client/Program.cs
  - DraCode.KoboldLair.Client/ServerSocketProxies.cs
  - DraCode.KoboldLair.Client/appsettings.json
  - DraCode.KoboldLair.Client/src/app-shell-init.ts
  - DraCode.KoboldLair.Client/src/app-shell.ts
  - DraCode.KoboldLair.Client/src/auth-store.ts
  - DraCode.KoboldLair.Client/src/components/index.ts
  - DraCode.KoboldLair.Client/src/components/kobold-component.ts
  - DraCode.KoboldLair.Client/src/components/needs-you-pill.ts
  - DraCode.KoboldLair.Client/src/components/notification-bell.ts
  - DraCode.KoboldLair.Client/src/components/preview-link.ts
  - DraCode.KoboldLair.Client/src/components/project-picker.ts
  - DraCode.KoboldLair.Client/src/components/server-selector.ts
  - DraCode.KoboldLair.Client/src/index.ts
  - DraCode.KoboldLair.Client/src/module-store.ts
  - DraCode.KoboldLair.Client/src/routes.ts
  - DraCode.KoboldLair.Client/src/services/api-client.ts
  - DraCode.KoboldLair.Client/src/services/auth-session.ts
  - DraCode.KoboldLair.Client/src/services/config.ts
  - DraCode.KoboldLair.Client/src/services/dock-layout.ts
  - DraCode.KoboldLair.Client/src/services/dock-overlay.ts
  - DraCode.KoboldLair.Client/src/services/dragon-connection.ts
  - DraCode.KoboldLair.Client/src/services/http.ts
  - DraCode.KoboldLair.Client/src/services/index.ts
  - DraCode.KoboldLair.Client/src/services/layout-mode.ts
  - DraCode.KoboldLair.Client/src/services/markdown.ts
  - DraCode.KoboldLair.Client/src/stores/index.ts
  - DraCode.KoboldLair.Client/src/stores/layout-store.ts
  - DraCode.KoboldLair.Client/src/stores/needs-you-store.ts
  - DraCode.KoboldLair.Client/src/stores/notification-store.ts
  - DraCode.KoboldLair.Client/src/theme-settings.ts
  - DraCode.KoboldLair.Client/src/types/css.d.ts
  - DraCode.KoboldLair.Client/src/views/agent-providers-tab.ts
  - DraCode.KoboldLair.Client/src/views/api-keys-page.ts
  - DraCode.KoboldLair.Client/src/views/board-tab.ts
  - DraCode.KoboldLair.Client/src/views/budgets-tab.ts
  - DraCode.KoboldLair.Client/src/views/decision-gate-panel.ts
  - DraCode.KoboldLair.Client/src/views/dragon-dock.ts
  - DraCode.KoboldLair.Client/src/views/dragon-page.ts
  - DraCode.KoboldLair.Client/src/views/git-tab.ts
  - DraCode.KoboldLair.Client/src/views/home-view.ts
  - DraCode.KoboldLair.Client/src/views/login-view.ts
  - DraCode.KoboldLair.Client/src/views/not-found-view.ts
  - DraCode.KoboldLair.Client/src/views/notifications-page.ts
  - DraCode.KoboldLair.Client/src/views/project-workspace.ts
  - DraCode.KoboldLair.Client/src/views/providers-page.ts
  - DraCode.KoboldLair.Client/src/views/run-view.ts
  - DraCode.KoboldLair.Client/src/views/runs-tab.ts
  - DraCode.KoboldLair.Client/src/views/settings-tab.ts
  - DraCode.KoboldLair.Client/src/views/settings-view.ts
  - DraCode.KoboldLair.Client/src/views/spec-tab.ts
  - DraCode.KoboldLair.Client/src/views/stats-tab.ts
  - DraCode.KoboldLair.Client/wwwroot/index.html
shaped-by: [FEATURE-003, FEATURE-026, FEATURE-029, FEATURE-033, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Web client

## Purpose

The browser interface of KoboldLair and the small host that serves it. People use it to sign in, see their projects, talk to Dragon, answer the decisions agents wait on, watch tasks and runs, merge feature branches and change settings. It keeps no project data of its own: everything comes from the server's REST API, its run event streams and the `/dragon` socket.

## Requirements

### Requirement: Host configuration endpoint

The system SHALL answer `GET /api/config` on the client host with the server address (`serverUrl`), whether sign-in is required (`authRequired`) and the `/wyvern` and `/dragon` paths, and never with a token. `KoboldLair:ServerUrl` defaults to `ws://localhost:57087` and `KoboldLair:AuthRequired` to false.

#### Scenario: Default configuration

- **Given** a client host with its shipped settings
- **When** `GET /api/config` is called without signing in
- **Then** it answers `serverUrl` `ws://localhost:57087` and `authRequired` false

#### Scenario: Page starts with a configured server

- **Given** a client host whose `ServerUrl` is `wss://lair.example`
- **When** the page loads in a browser with no stored override
- **Then** the configuration is read before the header is created, and REST calls go to `https://lair.example/api/v1`

### Requirement: Configuration precedence

The system SHALL let a server address stored in the browser (`koboldlair-config` in localStorage) win over the host's `serverUrl`, and SHALL always take `authRequired` from the host. When the configuration cannot be fetched, the page still starts on its local defaults.

#### Scenario: Stored address and stored sign-in flag

- **Given** a browser whose stored configuration holds another `serverUrl` and `authRequired` false, and a host with `authRequired` true
- **When** the page loads
- **Then** it uses the stored server address and requires sign-in

#### Scenario: Configuration unreachable

- **Given** `/api/config` answers with an error
- **When** the page loads with nothing stored
- **Then** it starts with server `ws://localhost:57087` and sign-in not required

### Requirement: Socket proxy

The system SHALL relay the client host's `/dragon` and `/wyvern` sockets to the same paths on the server, passing on only the caller's own `token` and `sessionId` query values. The target is `KoboldLair:ProxyServerUrl`, or `ServerUrl` when that is empty.

#### Scenario: Reconnecting to a Dragon session

- **Given** a browser opening `/dragon?sessionId=abc&token=t` on the client host
- **When** the host relays the socket
- **Then** the server receives both the token and the session id

#### Scenario: Separate address for the proxy

- **Given** `ServerUrl` is `ws://localhost:57087` and `ProxyServerUrl` is `http://server:8080`
- **When** a browser opens `/dragon` on the client host
- **Then** the host connects to `server:8080`, while `/api/config` still gives the browser `ws://localhost:57087`

### Requirement: Server certificate validation

The system SHALL validate the server's certificate on proxied sockets, except when `KoboldLair:AllowInvalidServerCertificate` is true and the host runs in Development.

#### Scenario: Setting used in production

- **Given** `KoboldLair:AllowInvalidServerCertificate` is true and the environment is Production
- **When** a socket is proxied to a server with an invalid certificate
- **Then** the setting is ignored and the certificate is not accepted

### Requirement: Archived pages are not served

The system SHALL answer 404 for every path under `/archive` on the client host.

#### Scenario: Request for an old page

- **Given** archived files exist under `wwwroot/archive`
- **When** a browser requests a path under `/archive`
- **Then** the host answers 404

### Requirement: Screen routes and sign-in guard

The system SHALL offer the hash routes `#/`, `#/login`, `#/settings` (and its `providers`, `agents`, `keys`, `budgets` tabs), `#/dragon`, `#/notifications` and `#/projects/{id}/{tab}`. When the host says sign-in is required, a signed-out person opening any known route but `#/login` is sent there. Any other hash shows "Page not found".

#### Scenario: Signed out with sign-in required

- **Given** `authRequired` is true and no token is stored
- **When** the person opens `#/settings`
- **Then** they are sent to `#/login`

#### Scenario: Project address without a tab

- **Given** a signed-in person
- **When** they open `#/projects/p1`
- **Then** they land on `#/projects/p1/board`

#### Scenario: Unknown address

- **Given** any person
- **When** they open `#/nowhere`
- **Then** the page says nothing lives at `/nowhere` and links back to the projects

### Requirement: GitHub sign-in

The system SHALL start sign-in by sending the browser to the server's `/auth/github/login`, and SHALL take the tokens from the returning address's fragment into the browser's store, removing them from the address bar.

#### Scenario: Returning from GitHub

- **Given** the server redirects back with `#access_token=…&refresh_token=…`
- **When** the page loads
- **Then** the person is signed in, the fragment is gone and the projects homepage opens

#### Scenario: Already signed in

- **Given** a signed-in person
- **When** they open `#/login`
- **Then** they are taken to `#/`

### Requirement: Session refresh

The system SHALL refresh the access token through `POST /auth/refresh` 60 seconds before it expires, and once after a REST call answers 401, then retry that call. A refresh answered 400 or 401 ends the session: the stored tokens are cleared and the page goes to `#/login`.

#### Scenario: Refresh refused

- **Given** a signed-in person whose refresh token is no longer valid
- **When** a REST call answers 401
- **Then** the refresh is refused, the tokens are cleared and the sign-in screen opens

#### Scenario: Server briefly failing

- **Given** a scheduled refresh is due and the server answers 500
- **When** the refresh runs
- **Then** the session is kept and the refresh is tried again after 30 seconds

### Requirement: Sign out

The system SHALL, on Sign out, ask the server to revoke the refresh token (`POST /auth/logout`), clear the stored tokens, notifications and Needs you list, close the Dragon connection and open the sign-in screen, whether or not the server answers.

#### Scenario: Server unreachable at sign out

- **Given** a signed-in person and an unreachable server
- **When** they choose Sign out
- **Then** the browser's tokens are cleared and `#/login` opens

### Requirement: Theme

The system SHALL offer the themes light, dark, neon and FinStat, keep the choice in the browser, and start a person who has chosen none on the browser's light or dark preference. The theme is applied before the page is drawn.

#### Scenario: No choice made

- **Given** a browser that prefers dark and has no stored theme
- **When** the page loads
- **Then** it is drawn dark from the start

### Requirement: Layout by window width

The system SHALL choose the layout by window width: phone below 900px, tablet from 900 to below 1280px, desktop from 1280px. Dragon is docked on a desktop, opens as an overlay from a "Dragon" button on a tablet, and has its own screen on a phone.

#### Scenario: Tablet overlay

- **Given** a project open in a 1000px wide window
- **When** the person presses the "Dragon" button and then Escape
- **Then** Dragon opens over the page, then closes with focus back on the button

### Requirement: Phone tab bar

The system SHALL show on a phone a bottom bar with Projects, Board, Dragon and Notifications, the last with its unread count. Board and Dragon follow the last project opened in that browser tab. Until one is opened, Board is disabled and Dragon shows the person's home conversation.

#### Scenario: No project opened yet

- **Given** a phone-width window in a new browser tab
- **When** the bar is drawn
- **Then** Board is disabled with "Open a project first"

#### Scenario: After opening a project

- **Given** the person opened project A in this tab
- **When** they tap Dragon
- **Then** project A's conversation opens full screen

### Requirement: Phone restrictions

The system SHALL not offer the workspace's Git and Settings tabs, the Layouts menu, preview management or the application settings on a phone. A direct link to one of those tabs or to the settings says they are on a computer.

#### Scenario: Link to the Git tab

- **Given** a phone-width window
- **When** `#/projects/p1/git` is opened
- **Then** the page says "Git is on a computer." with a link to the board

### Requirement: Projects homepage

The system SHALL list the signed-in person's projects as cards with status, execution state, unread notification count and task progress, each opening the project's board, asking the server with `scope=all`. With no token it shows "Sign in to see your projects", even when the host does not require sign-in.

#### Scenario: Project with failures

- **Given** a project with 3 of 10 tasks done and 1 failed
- **When** the homepage loads
- **Then** its card shows "3 of 10 tasks done" and "1 failed"

#### Scenario: Dragon registers a project

- **Given** the homepage is open
- **When** Dragon writes a specification that registers a project
- **Then** the cards reload

### Requirement: Homepage numbers

The system SHALL show, once the person has a project, tiles for active projects, tasks done this week, success rate and spend this month, and charts of the last 30 days' cost and of tasks by status per project. If the numbers cannot be loaded, the cards still show.

#### Scenario: Calls recorded without prices

- **Given** model calls in the last 30 days that all cost $0
- **When** the homepage loads
- **Then** the daily chart shows tokens instead of cost and names `CostTracking.Pricing`

#### Scenario: Numbers fail

- **Given** `GET /api/v1/stats` answers 500
- **When** the homepage loads
- **Then** it says the numbers could not be loaded and still lists the projects

### Requirement: Needs you

The system SHALL list on the homepage what waits on the person, grouped by project with the newest first: decisions, failed and blocked tasks, branches ready to merge, agent answers to review and verifications that gave up. Inside a project, the header instead shows how many other projects need the person, and nothing at zero.

#### Scenario: Another project waits

- **Given** the person is inside project A and one other project has an open decision
- **When** the header is drawn on a desktop
- **Then** it shows "1 other project needs you", linking to the homepage

### Requirement: Notifications

The system SHALL show the person's notifications in a header bell with the unread count ("99+" above 99) and the 20 first in its menu, and on a full page at `#/notifications`. Opening one marks it read on the server and opens its project.

#### Scenario: Opening an unread notification

- **Given** an unread notification about project A
- **When** the person chooses it in the bell
- **Then** it is marked read and project A opens

### Requirement: Polling

The system SHALL refresh notifications and Needs you every 15 seconds and an open board or runs list every 5 seconds, only while the page is visible, and again as soon as the page becomes visible. After a failed refresh the last loaded list stays.

#### Scenario: Hidden page

- **Given** a board open in a background browser tab
- **When** the person returns to it
- **Then** it refreshes at once, having made no scheduled refresh while hidden

### Requirement: Project picker

The system SHALL show inside a project a searchable header picker of the person's projects grouped by status, and open a chosen project on the tab the person is on.

#### Scenario: Switching on the Runs tab

- **Given** the person is on project A's Runs tab
- **When** they pick project B
- **Then** `#/projects/B/runs` opens

### Requirement: Project workspace

The system SHALL open a project at `#/projects/{id}/{tab}` with its name, status, execution state, preview and the tabs Board, Spec, Runs, Git, Stats and Settings. An unknown tab, or a project the server answers 404 for, shows "Page not found".

#### Scenario: Another person's project

- **Given** the server answers 404 for project X
- **When** the person opens `#/projects/X/board`
- **Then** they see "Page not found"

### Requirement: Dragon's width

The system SHALL widen the workspace's docked Dragon to 60% while focus is inside it or while "Keep expanded" is on, and otherwise keep it at the person's own width, by default 360px. In a window of 1600px or more the default is 30% of the workspace, between 360 and 1000px. A drag leaves Dragon at least 280px and the tabs 320px.

#### Scenario: Keyboard shortcut

- **Given** a desktop window with Dragon at rest and its input open
- **When** the person presses Alt+Shift+D in a project
- **Then** focus moves to Dragon's input and Dragon widens to 60%

### Requirement: Workspace layouts

The system SHALL keep each signed-in person's tab order, Dragon width and pin on the server for all their projects, saving 400 ms after a change. They can also save, load and delete named layouts (names up to 60 characters), which hold the open tab too.

#### Scenario: Reordered tabs

- **Given** a person moves Git before Spec in project A
- **When** they later open project B in another browser
- **Then** Git stands before Spec there as well

#### Scenario: Saving refused

- **Given** the server refuses a named layout with a reason
- **When** the person saves it
- **Then** the reason is shown and the name form stays open

### Requirement: Board

The system SHALL show a project's tasks in the columns To do, In progress, Verify, Done and "Failed · Cancelled", with priority, agent, any blocking reason, and the error of a failed or cancelled task cut at 160 characters. Only To do takes a person's moves, between its Critical, High, Normal and Low lanes, which sets the priority.

#### Scenario: Refused priority change

- **Given** a task in To do's Normal lane
- **When** the person moves it to High and the server refuses
- **Then** the card returns to Normal and the reason is shown

#### Scenario: Phone

- **Given** a phone-width window
- **When** the board is shown
- **Then** no card can be moved and there is no Retry or Cancel

### Requirement: Retry and cancel a task

The system SHALL offer Retry on a failed task, and Cancel, confirmed on the card, on any task that is not done, cancelled, in Verify or waiting on a person's decision. A refusal is shown on the card.

#### Scenario: Retry

- **Given** a failed task
- **When** the person presses Retry and the server accepts
- **Then** the card moves to To do without its error

#### Scenario: Cancel withdrawn

- **Given** the person pressed Cancel on a task
- **When** they press Keep
- **Then** nothing is sent and the task stays as it was

### Requirement: Specification tab

The system SHALL show the project's specification with its version, and its features with status, priority and recorded decisions, read only. A proposed decision shows Dragon's recommendation, or that it waits on the person; any other shows the person's reason.

#### Scenario: Proposed decision without a recommendation

- **Given** a feature with a proposed decision and no recommendation
- **When** the Spec tab opens
- **Then** the decision reads "Waiting on your decision"

### Requirement: Safe rendering of Markdown

The system SHALL render specifications and Dragon's replies as Markdown, keeping only an allowed set of elements and attributes. Links and images keep only http, https, mailto, fragment or relative targets, and http and https links open in a new tab.

#### Scenario: Script link

- **Given** a specification containing a link to `javascript:alert(1)`
- **When** it is shown
- **Then** the text appears but the link has no target

### Requirement: Runs list

The system SHALL list the project's runs together with the person's ad-hoc runs, marked "Ad-hoc", with status, who started it, start time and step progress. A failed run shows its summary.

#### Scenario: Pipeline and ad-hoc runs

- **Given** one run started by the pipeline on this project and one ad-hoc run
- **When** the Runs tab opens
- **Then** both are listed, one marked "Pipeline" and the other "Ad-hoc"

### Requirement: Live run view

The system SHALL show an opened run's plan steps and a live feed of its tool calls, reflections, step results and end, keeping the last 300 entries. The feed covers only what happens after opening. After a dropped connection it retries after 1, 3, then every 10 seconds without repeating entries.

#### Scenario: Run already ended

- **Given** a completed run
- **When** the person opens it
- **Then** its outcome and plan are shown, no live stream is opened and the feed is empty

#### Scenario: Unknown run

- **Given** the server answers 404 for the run
- **When** it is opened
- **Then** the view says the run is not known to the server

### Requirement: Branch review

The system SHALL list the project's branches besides the base branch with commits ahead and behind, last commit and whether each merges cleanly, and show a chosen branch's changed files and diff. The list loads on opening the tab and on Refresh only.

#### Scenario: Branch with conflicts

- **Given** a branch that conflicts with main in two files
- **When** the Git tab opens
- **Then** the branch is marked "Conflicts in 2 files"

### Requirement: Merging a branch

The system SHALL merge a chosen branch into the base only after a confirmation in the page, then say whether the branch was deleted and whether the feature was recorded in the changelog. A 409 answer is shown as not merged, with any conflicting files the server named.

#### Scenario: Conflict

- **Given** a branch that conflicts in `app.ts`
- **When** the person confirms the merge
- **Then** the page says it was not merged, that nothing changed, and names `app.ts`

### Requirement: Project statistics

The system SHALL show a project's task counts, success rate, average task time, spend, tokens and spend against its budget, with charts by status, agent type, day and model. Budget use turns to a warning at the server's threshold and to danger at 100%.

#### Scenario: Nothing recorded

- **Given** a project with no tasks, no model calls and no budget
- **When** the Stats tab opens
- **Then** the success rate and average task show dashes and the page says no project budget is set

### Requirement: Project settings

The system SHALL let a person switch a project's lifecycle layer, whether KoboldLair commits its lifecycle files (offered only while the layer is on), and each decision gate setting, or return a gate setting to the server default. It also shows the sandbox mode and warns when commands are not sandboxed. A refused change is undone on screen with the answer's status.

#### Scenario: Refused switch

- **Given** the lifecycle layer is off
- **When** the person switches it on and the server answers 403
- **Then** the switch returns to off and the page says the server answered 403

#### Scenario: Back to the default

- **Given** a project with its own question limit
- **When** the person chooses "Server default"
- **Then** a null value is sent for that setting alone

### Requirement: Public preview control

The system SHALL let a person publish a workspace folder as a public preview, then copy its link, republish or unpublish it, and keep it once the 30-day reminder is out. A phone shows only the link of a published preview.

#### Scenario: Previews not configured

- **Given** a server without previews set up
- **When** the workspace opens on a desktop
- **Then** the header reads "Preview: not set up on this server" and offers no publishing

### Requirement: Application settings tabs

The system SHALL show in `#/settings` only the tabs the server's capabilities allow: API keys for every signed-in person, Providers for those who may manage providers, Agents when provider management is also enabled, and Budgets for those who may manage budgets. A disabled feature's tab shows the server's hint.

#### Scenario: Ordinary person

- **Given** a signed-in person without administration rights
- **When** they open `#/settings/providers`
- **Then** only the API keys tab is offered and it is open

### Requirement: Provider and agent settings

The system SHALL let an administrator add, edit, delete and validate model providers and their model lists, set the default provider, and choose the provider and model of Dragon, Wyvern, Wyrm, the Kobolds and single Kobold types. A provider key can be entered but is only ever shown as Set, Missing or Not needed.

#### Scenario: Assigned provider was disabled

- **Given** Wyvern is assigned a provider that is no longer enabled
- **When** the Agents tab opens
- **Then** its choice is listed as "<name> (not available)"

#### Scenario: Emptying an orchestrator's provider

- **Given** Wyrm has a provider set
- **When** the administrator clears it and saves
- **Then** the page answers "Wyrm needs a provider." and does not change it

### Requirement: API keys

The system SHALL let a signed-in person create named API keys and revoke them after a confirmation. The secret is shown once, on creation, and removed from the page when that dialog closes.

#### Scenario: Secret shown once

- **Given** the person has just created a key
- **When** they close the dialog
- **Then** the key stays listed as Active but its secret can no longer be seen

### Requirement: Budget settings

The system SHALL let those allowed set the daily, monthly, per-project and per-task budgets in USD (0 for none) and the warning threshold, beside the current spend. The task budget is shown as not enforced. Where the server cannot store budgets, the form is not offered.

#### Scenario: Over budget

- **Given** a daily budget of $10 and $12 spent today
- **When** the Budgets tab opens
- **Then** the daily row shows 120% and "Over budget"

### Requirement: Dragon follows the opened project

The system SHALL keep one Dragon connection per page and replace the conversation shown with the opened project's own, or on the homepage with the person's home conversation. Without a token it connects only when the host does not require sign-in.

#### Scenario: Switching projects

- **Given** project A's conversation is open
- **When** the person opens project B
- **Then** A's messages are cleared and B's saved conversation is shown once the server confirms

#### Scenario: Sign-in required

- **Given** `authRequired` is true and no token is stored
- **When** Dragon's dock is shown
- **Then** its input is disabled with "Sign in to talk to Dragon"

### Requirement: Dragon reconnection

The system SHALL reconnect a dropped Dragon connection with growing delays from 2 up to 30 seconds and resume its session, or select the project again when the session is gone or does not answer within 1.5 seconds. When the server says Dragon cannot start, it stops reconnecting and shows the reason until another conversation is opened.

#### Scenario: Server restarted

- **Given** an open project conversation
- **When** the server restarts and no longer has the session
- **Then** the page reconnects, selects the project again and shows its saved conversation

#### Scenario: Dragon not configured

- **Given** the server has no provider for Dragon
- **When** the dock connects
- **Then** it reads "not started" with the server's reason and does not reconnect

### Requirement: Talking to Dragon

The system SHALL show Dragon's reply as it is written, with what Dragon is doing, and offer Stop while a reply runs. A message sent meanwhile is shown as waiting until the reply before it ends. Under each reply it shows what was changed and, folded, the output of the tools it read from, when the server sends them.

#### Scenario: Second message while Dragon answers

- **Given** Dragon is answering a message
- **When** the person sends another
- **Then** it is marked as waiting and the dock says it waits until Dragon finishes this reply

### Requirement: Project offered from the chat

The system SHALL keep the opened project's conversation when Dragon loads another project from the chat, and offer to open that project or to stay.

#### Scenario: Stay here

- **Given** project A is open and Dragon loaded project B
- **When** the person chooses "Stay here"
- **Then** the notice goes and A's conversation continues

### Requirement: Decision cards

The system SHALL show a project's open decisions above its Dragon chat, at most five at once with how many more wait. An opened card offers the decision's options and, when allowed, free text; a recommended answer can be accepted without opening it, or all shown at once when two or more carry one. The homepage's dock shows no cards.

#### Scenario: More than a round

- **Given** seven open decisions in the project
- **When** the dock is shown
- **Then** five cards are listed with "2 more waiting"

#### Scenario: Answer not taken

- **Given** a card whose question accepts only its options
- **When** the server answers `InvalidAnswer`
- **Then** the card stays open for another answer and shows the server's reason

#### Scenario: Answer taken

- **Given** a card waiting for an answer
- **When** the server reports it resolved
- **Then** the card goes, and the notifications and Needs you lists refresh
