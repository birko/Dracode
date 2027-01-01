---
id: TASK-400
parent: STORY-063
feature: null
# status — one of: todo, in-progress, verify (code done, sign-off pending), done, cancelled
status: verify
priority: P2
# assignee — one of: agent (default), unassigned, human, or an installed agent type's name; ai is read as agent, never written
assignee: agent
created: 2026-12-29
# depends-on: task or story ids this task waits for — see the tasks skill's slicing.md § Where the edges live
depends-on: []
blocks: []
# findings: ids this task remediates — from a review/audit/harvest/drill pass, or from ordinary
# field use with no pass behind it at all. Prefixes: see /tasks intake
findings: [SH-208, SH-209, SH-210, SH-211, SH-214, SH-212, SH-213, SH-215, SH-216, SH-217]
pr: null
github-issue: null
jira-key: null
---

# The command-line agent: questions, outcomes and settings

## Context

Found by the first spec harvest and confirmed against the code at 433f1a4b (TASK-359) by reading; not reproduced by running it.

- **SH-208 (P2).** The agent's ask_user never reaches the person in interactive mode: the message type is printed as unescaped Spectre markup and throws.
  - Where: `DraCode/Program.cs:110`
  - When: The agent calls ask_user in the CLI's interactive mode, which is the default.
  - Fix: Escape the type ([[...]]) in the default branch and ignore 'prompt', which the callback draws.
- **SH-209 (P2).** A failed task is reported as "completed successfully".
  - Where: `DraCode/Program.cs:556-557`
  - When: Any CLI task whose model call fails, has no API key, is cut off or runs out of iterations (10 by default).
  - Fix: Use RunWithOutcomeAsync and report success only for AgentRunOutcome.Completed.
- **SH-210 (P2).** The closing line always reads N/N and the exit code is 0, even when tasks failed.
  - Where: `DraCode/Program.cs:566`
  - When: A script runs several tasks and one fails: it reads (2/2) and exit code 0.
  - Fix: Count the failures, print done/total and set Environment.ExitCode = 1 when any failed.
- **SH-211 (P2).** The shipped ${OPENAI_API_KEY}-style placeholders are never expanded, so setting the documented variable has no effect.
  - Where: `DraCode/Program.cs:366-370`
  - When: The shipped appsettings.json with OPENAI_API_KEY set as documented: the provider refuses the key.
  - Fix: Expand ${NAME} values from the environment and drop the lookup by setting key.
- **SH-214 (P2).** The Verbose and Interactive settings are read but always overwritten by a prompt.
  - Where: `DraCode/Program.cs:313,326`
  - When: Agent:Interactive=false in the settings, or --provider --quiet --task run from a script or CI without a terminal: the prompt is asked or fails.
  - Fix: Ask only when neither an argument nor the setting gives a value, and never when the input is redirected.
- **SH-212 (P3).** A provider name with no exact match in the settings silently runs on the OpenAI client.
  - Where: `DraCode/Program.cs:355,371`
  - When: --provider=Claude, or --provider=zai with the shipped settings.
  - Needs: a provider name that is not spelled as in the settings
  - Fix: Match the name ignoring case and stop with the list of configured names when there is none.
- **SH-213 (P3).** The configured default provider is neither marked nor preselected in the provider list.
  - Where: `DraCode/Program.cs:295-308`
  - When: Agent:Provider is set to claude and the person presses Enter in the list: openai runs.
  - Needs: Agent:Provider other than the first listed
  - Fix: Add the default provider first, and show displayName through a converter.
- **SH-215 (P3).** PromptTimeout cannot take effect for a console prompt.
  - Where: `DraCode/Program.cs:514-550`
  - When: ask_user with --prompt-timeout=5 and nobody answering, once SH-208 is fixed.
  - Needs: SH-208 fixed first
  - Fix: Run the prompt off the calling thread, with a cancellable read (AskAsync and a token).
- **SH-216 (P3).** A task that is a single quote character crashes the program.
  - Where: `DraCode/Program.cs:426-427`
  - When: A task that is just a quote character, for example --task="a,'" split at the comma.
  - Fix: Require candidate.Length >= 2.
- **SH-217 (P3).** Untitled multi-line text from display_text has its first line shown as a title.
  - Where: `DraCode/Program.cs:81-91`
  - When: The agent calls display_text with several lines and no title.
  - Fix: Have the tool's message tell a title apart, or show the whole text in the body.

## Acceptance criteria

- [x] SH-208 no longer happens
- [x] SH-209 no longer happens
- [x] SH-210 no longer happens
- [x] SH-211 no longer happens
- [x] SH-214 no longer happens
- [x] SH-212 no longer happens
- [x] SH-213 no longer happens
- [x] SH-215 no longer happens
- [x] SH-216 no longer happens
- [x] SH-217 no longer happens
- [x] Tests: each fixed case fails without its fix

## Out of scope

- Other findings of the same harvest

## Human test plan

- [ ] In a real terminal, run the CLI with a working provider and a task that makes the agent ask something: the question shows, and your answer reaches the agent

## Implementation plan

1. Move the run out of `Program.cs` into `CliSettings` (the file and the arguments) and `CliApp` (the console, the environment and the agent's creation passed in), so the tests run the whole program.
2. Unknown message types are escaped, and `prompt` is left to the question's own panel (SH-208).
3. `RunWithOutcomeAsync` decides a task's result; its reason is shown, the closing line counts the completed ones, exit code 1 when one was not (SH-209, SH-210).
4. `${NAME}` is replaced from the environment; a setting whose variable is not set is left out and named. The lookup by setting name is gone (SH-211).
5. Providers match in any case, an unknown one stops the run (SH-212); the default one is first and marked (SH-213).
6. Verbose and Interactive are asked for only when nothing gives them, and nothing is asked without a terminal (SH-214).
7. The question's read is cancellable and ends at the timeout (SH-215). One quote character is a task (SH-216). Displayed text is shown whole in the body, its title as the first line (SH-217).
