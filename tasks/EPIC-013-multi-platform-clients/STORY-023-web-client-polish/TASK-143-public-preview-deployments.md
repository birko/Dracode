---
id: TASK-143
parent: STORY-023
feature: FEATURE-026
status: done
priority: P3
assignee: ai
created: 2026-11-12
depends-on: []
blocks: []
pr: null
github-issue: null
jira-key: null
---

# Public preview deployments of projects on subdomains

## Context

FEATURE-026 D23 (deferred, owner 2026-11-12): a project KoboldLair builds can be deployed as a public preview on its
own subdomain (e.g. `flappy-dragon.<host>`). The new workspace reserves a Preview link for it (D11). Kept out of the
UI rebuild because it needs its own decisions first.

## Acceptance criteria

- [x] Grill the open questions before building: where previews run (which host, container per project or static
      hosting), DNS / wildcard certificate, what a project must provide to be deployable, who may publish (owner only?),
      how a preview is torn down, and isolation (untrusted generated code on a public subdomain). Grilled 2026-12-02
      (below); the hosting half is TASK-248.
- [x] **Publish** (owner or admin, an explicit action each time, never automatic) copies one folder of the project's
      workspace to `KoboldLair:Previews:Path/<name>/`, replacing the previous copy.
      - The folder is suggested on the first Publish: the one holding `index.html`, with `dist/`, `build/` and
        `public/` checked first. The owner confirms or picks another, and the project remembers it.
      - A folder without `index.html` is refused. No build step runs at Publish.
- [x] **What is copied:** regular files only (symlinks are skipped, never followed), and nothing whose name starts with
      a dot (`.git`, `.env`).
      - At most `Previews:MaxBytes` (100 MB) and `Previews:MaxFiles` (5,000). Publish refuses anything over, rather than
        publishing part of it.
      - The result lists what was skipped.
- [x] **The name** is the project's name plus a random suffix (`flappy-dragon-7k3f`). It stays the same across
      republishes until Unpublish, and the next Publish after an Unpublish gets a new suffix.
- [x] **Unpublish** deletes the copy. Deleting a project unpublishes its preview; cancelling it does not.
- [x] **Reminder:** 30 days after a Publish, the owner gets a notification (the bell and Dragon) saying the preview has
      been public for 30 days, with Keep and Unpublish.
      - Keep silences it for another 30 days.
      - Ignoring it changes nothing: there is no automatic expiry.
- [x] **Offered in three places:**
      - The workspace's reserved Preview link shows the address, when it was last published and its size, with
        Publish (and the folder choice), Unpublish and Copy link. A phone shows the link only.
      - REST: `GET`/`POST`/`DELETE /api/v1/projects/{id}/preview`, owner-scoped.
      - Warden's tool: `preview status|publish|unpublish`.
- [x] **Off until configured:** without `Previews:Path` and the preview domain, the workspace says previews are not set
      up on this server, and Publish is refused. TASK-248 switches them on at the godzilla release.
- [x] Tests for each rule above

## Out of scope

- The web UI layout (FEATURE-026 D8–D22)
- Running apps or backends as previews (deferred by the grill, FEATURE-026 D23)
- Serving previews: the preview domain, the static server and opening one from another machine (TASK-248)

## Human test plan

- [x] On a throwaway server with `Previews:Path` set to a scratch folder and a dummy domain, publish a sample project:
      the folder holds exactly its files, without dot-files or linked targets; republish keeps the name; Unpublish
      empties it; deleting the project removes it. Opening it from another machine is TASK-248's test.

## Implementation plan

Grilled with the owner 2026-12-02:

- **Static files only.** The project's built output (HTML, JS, CSS, WASM) is served as files. Running apps or backends
  are deferred, to be decided after static previews have been used.
- **A dedicated preview domain**, separate from KoboldLair's, with one subdomain per preview.
  - A preview can reach neither KoboldLair's cookies or storage nor another preview's.
  - The domain is chosen at the godzilla release (TASK-248).
- **Hand-off.** KoboldLair writes `Previews:Path/<name>/`, and a separate static web server on godzilla serves it.
  KoboldLair handles no DNS, certificates or serving.
- **Who may publish:** the owner or an admin, by an explicit Publish each time. Nothing goes public automatically.
- **Visibility:** anyone with the link, unlisted, with a random suffix in the name.
- **Taking it down:** Unpublish, or deleting the project. There is no expiry, but a reminder every 30 days offers Keep
  or Unpublish.
- **Source:** files as they are, from one folder the owner confirms. No build step at Publish, so no generated code
  runs unwatched.
- **What is copied:** regular files only, no dot-files, at most 100 MB and 5,000 files, and refused if over.
- **The address** is stable until Unpublish.
- **Built now, switched on at release.** The Preview control is offered only once the path and the domain are set.

## Notes

- **Done 2026-12-02.**
  - **Library:**
    - `PreviewService` with `PreviewOptions` (`KoboldLair:Previews`: `Path`, `Domain`, `MaxBytes`, `MaxFiles`,
      `ReminderDays`);
    - `Project.Preview`, a `ProjectPreview` stored in the new `PreviewJson` column, which an older table gains through
      the column repair;
    - `ProjectService.Previews`, so deleting a project removes its preview;
    - Warden's `PreviewTool` (`preview`; `status` counts as a read in `TurnReceipt`).
  - **Server:**
    - `GET`/`POST`/`DELETE /api/v1/projects/{id}/preview` and `POST .../preview/keep`, owner-scoped. 409 when previews
      are off, 422 for a refused folder.
    - `PreviewReminderJob`, run every hour through `AddRecurringJob`, raises one `preview_reminder` notification per
      due preview.
  - **Web:** `kobold-preview-link` in the workspace header.
    - Unpublished: "Publish preview", with the suggested folder.
    - Published: a link that opens in a new tab (`noopener`), and Manage with Copy link, Republish, Keep after the
      reminder, and Unpublish.
    - Off on this server: it says previews aren't set up here.
    - On a phone: the link only.
  - **Publishing details:**
    - Files are copied to a staging folder, then swapped in, so a half-copied build is never served.
    - The name is the project's slug plus 6 random characters, rather than the grill's example of 4, so it is harder
      to guess.
  - **The reminder has no buttons:** a bell notification carries no actions. It names the address and points to the
    workspace's Preview, or Dragon, for Keep and Unpublish. Keep appears there once the reminder is out.
- **Found on the way, a TASK-049 bug.**
  - On Windows, `DaemonState.Read` could throw a sharing violation when it met the daemon swapping in a new
    `daemon.json`. It surfaced as an intermittent failure of the two-spawns test under full-suite load.
  - Reads now open the file sharing read, write and delete, and retry for up to 10 x 25 ms. That way a reader also
    never blocks the swap.
  - The daemon tests then passed 6 times in a row (42 runs).
- **Tests.**
  - `PreviewServiceTests` (10): off until configured, the suggested folder, regular files only with dot-entries and a
    link skipped, the four refusals, republish, unpublish, and the reminder clock.
  - The link in that test falls back to a Windows junction, which needs no rights, so it is never skipped.
  - `PreviewToolTests` (3), `PreviewEndpointsTests` (4), `PreviewReminderJobTests` (2), and in `ProjectDeletionTests`,
    deleting unpublishes.
  - Playwright `preview.spec.ts` (5); the whole web suite passes, 206/206.
  - Mutations: copying dot-files, following links, removing the file cap, and keeping the preview on delete each fail a
    test.
  - Full suite 994/994. The client type-check adds no errors: the 32 it reports are all inside Birko.Web's components,
    as before this change.
- **Human test** on a throwaway server (Testing, port 57219, `Previews:Path` scratch, domain `preview.test`), on a
  "Flappy Dragon" project whose `dist/` held `.env`, `.git/` and a `secrets` junction to an outside folder:
  - GET suggested `dist`.
  - Publish answered `https://flappy-dragon-q08zwg.preview.test/` and copied exactly `index.html` and `js/app.js`,
    reporting `.env`, `.git` and `secrets` as left out.
  - A republish after a change kept the address and replaced the files.
  - Unpublish answered 204 and left the folder empty. Publishing again gave a new address.
  - Cancelling and deleting the project removed the preview, and the folder the junction pointed at was untouched.
  - Opening a preview from another machine is TASK-248's test.
