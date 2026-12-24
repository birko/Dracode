---
id: STORY-062
parent: EPIC-022
status: planned
created: 2026-12-23
theme: security-tenancy
---

# Security & tenancy

## User story

As the owner of a KoboldLair server with more than one user, I want each person to reach only their own projects, so
that signing in does not open everyone else's work or the server's secrets.

## Behaviour

- Another person's project, session or run reads as not found on every route, sockets included
- No command, preview or token gives more than its caller holds
