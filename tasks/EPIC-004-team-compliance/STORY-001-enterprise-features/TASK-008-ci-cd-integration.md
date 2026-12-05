---
id: TASK-008
parent: STORY-001
status: done
priority: P1
assignee: ai
created: 2026-05-28
depends-on: [TASK-049, TASK-185]
blocks: []
pr: 156
github-issue: null
jira-key: null
feature: FEATURE-003
---

# CI/CD integration (GitHub Actions + Docker)

## Context

Build + test + publish pipelines so DraCode can be deployed as a containerized service.

## Acceptance criteria

- [x] `.github/workflows/ci.yml` — build + run all tests, on demand (decided 2026-12-05)
- [x] `.github/workflows/image.yml` — on demand: build the KoboldLair.Server and KoboldLair.Client images, push them to GHCR from main (decided 2026-12-05: on demand, no AppHost image)
- [x] `Dockerfile.koboldlair-server` + `Dockerfile.koboldlair-client`
- [x] `docker-compose.yml` for local + dev environment
- [x] CI matrix: Windows + Linux build (cross-platform validation)
- [x] CI badge added to README

## Out of scope

- Kubernetes manifests (could be follow-up if demand appears)
- Multi-arch Docker images (linux/arm64 — future)

## Implementation plan

Grilled with the user 2026-12-05.

- **Triggers.** CI and the images run only on demand (Actions → Run workflow, `workflow_dispatch`), as in the user's
  other projects. There are no push or pull-request triggers. Images are pushed only from `main`.
- **Images.** `koboldlair-server` and `koboldlair-client`. AppHost is dropped: it is Aspire's local orchestrator, not a
  container.
- **Registry.** GHCR: `ghcr.io/birko/koboldlair-server` and `-client`, tagged `:main` and `:<sha>`. The Birko.Framework
  and Birko.Web revisions are image labels, and the newest 40 versions are kept (Symbio's `image.yml` is the model).
- **Birko sources.** Birko.Framework and Birko.Web (both public) are checked out beside DraCode at `main` and passed as
  named build contexts, as Symbio does.
- **CI matrix.** Build and run all tests on `windows-latest` and `ubuntu-latest`. Whatever fails on Linux is fixed, or
  marked Windows-only, in this task.
- **Server toolchain.** The .NET SDK image (git and bash included) plus Node LTS and Python 3, so generated projects
  build and verify in the container. An `EXTRA_APT_PACKAGES` build argument adds more tools per deployment.
- **Compose.** Server and client, with the projects folder and the SQLite database on one named volume and sign-in on.
  Secrets come from `.env`: `.env.example` is committed and `.env` is ignored. The client reaches the server by service
  name.
- **godzilla.** Later: a task is filed for the stack.

## Notes

- **Code done 2026-12-05; in verify** until the first runs of `CI` and `Image` on GitHub are green. A
  `workflow_dispatch` workflow can be started only once its file is on the default branch, so those runs come after
  the merge.
- **Added.**
  - `Dockerfile.koboldlair-server`, `Dockerfile.koboldlair-client`, `.dockerignore` (an allowlist), `docker-compose.yml`,
    `.env.example`.
  - `.github/workflows/ci.yml` and `image.yml`, both `workflow_dispatch` only.
  - The README badges.
  - `KoboldLair:ProxyServerUrl` on the client host: in compose, the browser and the client host reach the server at
    different addresses.
- **Checked locally (Docker Desktop).**
  - Both images build: server 1.76 GB (git 2.43, bash 5.2, Node 22, Python 3.12, .NET 10 SDK, running as `app`), client
    365 MB.
  - A compose smoke stack on throwaway secrets and its own volume, removed afterwards:
    - the server starts on the volume; the client serves the page and `/api/config`;
    - a Dragon socket on the client's port is refused without a token (502 from the proxy) and reaches the server's
      Dragon session through `http://server:8080` with one;
    - with no provider configured, Dragon says so, as it should.
  - `HOME` moved onto the volume after the smoke run showed the data-protection keys outside it.
- **Linux.** The full suite was run in a throwaway container from the server image, on a copy of the sources.
  - The first run had 5 failures: 1048/1053.
    - `DaemonLifecycleTests`: hard-coded `C:\` paths. The test now uses platform paths; the code was already
      platform-neutral.
    - `SpecificationPathLookupTests` (3): a backslash is not a separator on Linux. By the user's choice the lookup now
      treats `\` as a separator everywhere, in both repositories.
    - `AdHocSandboxTests`: Birko's `WorkspacePath.Resolve` read every `/`-path as workspace-relative, re-rooting real
      absolute paths on Linux. By the user's choice it was fixed in Birko first: TASK-1067 (4e8f6465).
  - After the fixes: Linux 1053/1053, Windows 1053/1053; the solution builds.
- **Filed.** TASK-253 (the godzilla stack), which TASK-248 now also waits on.
- **To verify after the merge.** Run Actions → CI (both legs green) and Actions → Image on main (both images pushed to
  GHCR). The GHCR packages turned out public: they inherit the public repository's visibility.
- **Verified on GitHub 2026-12-05.**
  - **Image** run 47560226977 on main: both images built and pushed to GHCR (`:main`, `:<sha>`), and the cleanup ran.
  - **CI** run 47560223624 failed on both legs at the client build: `build.js` looks for a `Birko/Web` folder above
    the client, and the checkouts had no `Birko` folder. PR 157 checks them out under `Birko/`.
  - **CI** run 47565416439: windows-latest and ubuntu-latest green, build and every test.
