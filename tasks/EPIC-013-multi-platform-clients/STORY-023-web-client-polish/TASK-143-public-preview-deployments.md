---
id: TASK-143
parent: STORY-023
feature: FEATURE-026
status: todo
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
- [ ] **Publish** (owner or admin, an explicit action each time, never automatic) copies one folder of the project's
      workspace to `KoboldLair:Previews:Path/<name>/`, replacing the previous copy.
      - The folder is suggested on the first Publish: the one holding `index.html`, with `dist/`, `build/` and
        `public/` checked first. The owner confirms or picks another, and the project remembers it.
      - A folder without `index.html` is refused. No build step runs at Publish.
- [ ] **What is copied:** regular files only (symlinks are skipped, never followed), and nothing whose name starts with
      a dot (`.git`, `.env`).
      - At most `Previews:MaxBytes` (100 MB) and `Previews:MaxFiles` (5,000). Publish refuses anything over, rather than
        publishing part of it.
      - The result lists what was skipped.
- [ ] **The name** is the project's name plus a random suffix (`flappy-dragon-7k3f`). It stays the same across
      republishes until Unpublish, and the next Publish after an Unpublish gets a new suffix.
- [ ] **Unpublish** deletes the copy. Deleting a project unpublishes its preview; cancelling it does not.
- [ ] **Reminder:** 30 days after a Publish, the owner gets a notification (the bell and Dragon) saying the preview has
      been public for 30 days, with Keep and Unpublish.
      - Keep silences it for another 30 days.
      - Ignoring it changes nothing: there is no automatic expiry.
- [ ] **Offered in three places:**
      - The workspace's reserved Preview link shows the address, when it was last published and its size, with
        Publish (and the folder choice), Unpublish and Copy link. A phone shows the link only.
      - REST: `GET`/`POST`/`DELETE /api/v1/projects/{id}/preview`, owner-scoped.
      - Warden's tool: `preview status|publish|unpublish`.
- [ ] **Off until configured:** without `Previews:Path` and the preview domain, the workspace says previews are not set
      up on this server, and Publish is refused. TASK-248 switches them on at the godzilla release.
- [ ] Tests for each rule above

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
