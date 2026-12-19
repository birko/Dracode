---
id: STORY-061
parent: EPIC-021
status: in-progress
created: 2026-12-15
theme: reuse-dead-code
---

# Reuse & dead code

## User story

As a maintainer, I want prompts without repeated or unreachable instructions and classes small enough to change
safely, so that a fix to the pipeline is made in one place.

## Behaviour

- A prompt carries only instructions its agent can act on, for the stack of the project at hand
- Drake and Kobold are split along the seams the review named, with behaviour unchanged
