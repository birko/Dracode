---
area: command-line-agent
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode/Program.cs
  - DraCode/appsettings.json
shaped-by: []
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Command-line agent

## Purpose

A console program that runs one AI coding agent on one or more tasks in a local folder, without the KoboldLair server. A developer picks a provider, gives tasks as arguments, in a settings file or at a prompt, and watches the agent's tool calls and answers in the terminal. It shares the agent, tool and provider library with KoboldLair, but keeps no projects, plans or history of its own.

## Requirements

### Requirement: Settings file selection

The system SHALL read its settings from one JSON file: the path in the `APPSETTINGS_PATH` environment variable when it is set, else `appsettings.local.json` beside the program when that exists, else `appsettings.json` beside the program. The files are not merged.

#### Scenario: Local file replaces the default

- **Given** `APPSETTINGS_PATH` is unset and both `appsettings.local.json` and `appsettings.json` are beside the program
- **When** the program starts
- **Then** only `appsettings.local.json` is read, and a provider defined only in `appsettings.json` is not known

#### Scenario: Explicit path wins

- **Given** `APPSETTINGS_PATH` names an existing file and `appsettings.local.json` also exists
- **When** the program starts
- **Then** only the file named by `APPSETTINGS_PATH` is read

### Requirement: Missing settings file tolerated

The system SHALL start with built-in defaults, and no message about it, when the chosen settings file does not exist.

#### Scenario: Wrong explicit path

- **Given** `APPSETTINGS_PATH` names a file that does not exist
- **When** the program starts
- **Then** it behaves as with an empty settings file and does not fall back to `appsettings.json`

### Requirement: Invalid settings file stops the program

The system SHALL end with an unhandled error, before any prompt, when the chosen settings file is not valid JSON.

#### Scenario: Broken JSON

- **Given** the chosen settings file has a missing closing brace
- **When** the program starts
- **Then** it ends with a JSON parsing error and runs no task

### Requirement: Built-in defaults

The system SHALL use these values for settings missing from the `Agent` section and the arguments: provider `openai`, 10 iterations, a prompt timeout of 300 seconds, model depth 5, no default prompt response, and the current directory as working directory. A number setting written as anything but a JSON number also takes its default.

#### Scenario: Iterations not set

- **Given** the shipped settings file, which has no `MaxIterations`
- **When** the program runs a task without `--max-iterations`
- **Then** the settings table shows Max Iterations 10

#### Scenario: Number written as text

- **Given** the settings file has `"MaxIterations": "25"`
- **When** the program runs without `--max-iterations`
- **Then** 10 iterations are allowed

### Requirement: Arguments override settings

The system SHALL let `--provider=`, `--max-iterations=`, `--prompt-timeout=`, `--default-prompt-response=` and `--model-depth=` replace the matching value of the settings file. Argument names are matched in any letter case, and when one is repeated the last wins.

#### Scenario: Iterations from the command line

- **Given** the settings file has `"MaxIterations": 20`
- **When** the program is started with `--max-iterations=5`
- **Then** each task may take at most 5 iterations

### Requirement: Verbose and interactive arguments

The system SHALL turn verbose output on with `--verbose` or `--verbose=true` and off with `--no-verbose`, `--quiet` or `--verbose=false`, and interactive mode on with `--interactive` or `--interactive=true` and off with `--no-interactive`, `--non-interactive` or `--interactive=false`.

#### Scenario: Quiet run

- **Given** any settings file
- **When** the program is started with `--quiet --no-interactive`
- **Then** it asks neither about verbose output nor about interactive mode, and the settings table shows both as No

### Requirement: Malformed argument values stop the program

The system SHALL end with an unhandled format error, running no task, when `--max-iterations=`, `--prompt-timeout=` or `--model-depth=` is not a whole number, or `--verbose=` or `--interactive=` is not `true` or `false`.

#### Scenario: Yes instead of true

- **Given** any settings file
- **When** the program is started with `--verbose=yes`
- **Then** it ends with a format error before any prompt or task

### Requirement: Unknown arguments ignored

The system SHALL ignore, without a message, any argument it does not recognise.

#### Scenario: Working directory argument

- **Given** the settings file has `"WorkingDirectory": "./"`
- **When** the program is started with `--working-directory=C:/other`
- **Then** no warning is shown and the working directory stays `./`

### Requirement: Provider choice at start

The system SHALL ask the person to pick a provider from the configured ones when `--provider=` was not given and more than one is configured. The list follows the order of the settings file and does not mark or preselect the configured default.

#### Scenario: Several providers

- **Given** the shipped settings file with six providers
- **When** the program is started without `--provider=`
- **Then** a list titled "Select an AI Provider:" is shown and the picked provider is used

#### Scenario: One provider

- **Given** a settings file with one provider entry
- **When** the program is started without `--provider=`
- **Then** no list is shown and the provider named by `Agent.Provider` is used

### Requirement: Mode questions at start

The system SHALL ask "Enable verbose output?" unless a verbose argument was given, and "Enable interactive mode?" unless an interactive argument was given. The answers replace the `Verbose` and `Interactive` values of the settings file.

#### Scenario: Settings file does not suppress the question

- **Given** the settings file has `"Verbose": true` and `"Interactive": false`
- **When** the program is started without verbose or interactive arguments
- **Then** both questions are asked and the answers decide

### Requirement: Default response offered

The system SHALL offer to set a default response for prompts, suggesting "I don't have that information", when the person answers No to the interactive mode question and no default response is set. It is not offered when interactive mode was switched off by an argument.

#### Scenario: Switched off at the question

- **Given** no default prompt response is set
- **When** the person answers No to "Enable interactive mode?"
- **Then** the program asks "Set a default response for prompts?", with No as the default answer

### Requirement: Unattended runs need every choice given

The system SHALL end with an unhandled error when a start question has to be asked and the terminal is not interactive.

#### Scenario: Script gives only provider and task

- **Given** the program runs from a script with input redirected
- **When** it is started with `--provider=openai` and `--task=` but no verbose or interactive argument
- **Then** it ends with "Cannot show selection prompt since the current terminal isn't interactive." and runs no task

### Requirement: Provider settings lookup

The system SHALL take the provider's settings from the entry of `Agent.Providers` whose name equals the chosen provider exactly, including letter case, and pass all of the entry's values to the provider.

#### Scenario: Named entry

- **Given** the shipped settings file
- **When** the program is started with `--provider=ollama`
- **Then** model `llama3.2` at `http://localhost:11434` is used

### Requirement: Provider type decides the client

The system SHALL create the provider client named by the entry's `type` value, not by the entry's own name, so one type can have several named entries. Without an entry or a `type` value, the type is `openai`.

#### Scenario: Custom entry name

- **Given** an entry `my-local` with `"type": "ollama"`
- **When** the program is started with `--provider=my-local`
- **Then** the settings table shows Provider `my-local` and Type `ollama`, and the Ollama client is used

#### Scenario: Provider without an entry

- **Given** the shipped settings file, which has no `zai` entry
- **When** the program is started with `--provider=zai`
- **Then** the settings table shows Provider `zai` and Type `openai`, and the OpenAI client is used with no API key

### Requirement: Unregistered provider type stops the run

The system SHALL end with an unhandled error listing the available providers when the provider's `type` is not one the library registers. No task runs.

#### Scenario: Misspelled type

- **Given** a provider entry with `"type": "opnai"`
- **When** the first task is about to start
- **Then** the program ends with "Provider 'opnai' is not registered. Available providers: ..."

### Requirement: Environment override of provider settings

The system SHALL replace a value of the provider's entry by a non-blank environment variable that has the same name as the setting, or that name in capitals. Only settings present in the entry can be replaced.

#### Scenario: Setting name as variable

- **Given** the provider entry has `"model": "gpt-4o"` and the environment has `MODEL=gpt-4.1`
- **When** the program runs a task
- **Then** the provider is called with model `gpt-4.1`

### Requirement: Placeholders are not expanded

The system SHALL pass a provider value written as `${NAME}` on as that literal text; it does not read the environment variable named inside it.

#### Scenario: Shipped OpenAI entry

- **Given** the shipped settings file with `"apiKey": "${OPENAI_API_KEY}"` and `OPENAI_API_KEY` set in the environment, but no variable named `apiKey` or `APIKEY`
- **When** a task runs with `--provider=openai`
- **Then** the request is sent with the text `${OPENAI_API_KEY}` as its key

### Requirement: Tasks from settings and arguments

The system SHALL run the tasks of `Agent.Tasks` (one string or a list of strings) first and then those of each `--task=` argument, in order. Blank tasks are left out.

#### Scenario: Both sources

- **Given** the settings file has `"Tasks": ["first"]`
- **When** the program is started with `--task=second`
- **Then** it runs two tasks, "first" and then "second"

### Requirement: Commas separate tasks in an argument

The system SHALL split the value of `--task=` at every comma into separate tasks, trimming each and dropping empty ones. Tasks from the settings file are not split.

#### Scenario: Two tasks in one argument

- **Given** no tasks in the settings file
- **When** the program is started with `--task="write the code,write the tests"`
- **Then** it runs two tasks

#### Scenario: Comma inside a sentence

- **Given** no tasks in the settings file
- **When** the program is started with `--task="Create a page, with a form"`
- **Then** it runs "Create a page" and "with a form" as two tasks

### Requirement: Tasks asked for when none given

The system SHALL ask for tasks one per line, ending at an empty line, when neither the settings file nor the arguments give any. When none are entered it ends without running anything.

#### Scenario: Nothing entered

- **Given** no tasks in the settings file or arguments
- **When** the person presses Enter at "Task 1:"
- **Then** the program ends with no task run

### Requirement: Task read from a file

The system SHALL use a file's content as the task when the task text, trimmed and without one pair of surrounding quotes, is the path of an existing file. A relative path is looked up in the current directory first and then in the working directory.

#### Scenario: Task file in the working directory

- **Given** `todo.md` exists in the working directory but not in the current directory
- **When** the program is started with `--task=todo.md`
- **Then** it shows "Loaded task from file:" with the path, and the agent gets the file's content as its task

#### Scenario: File cannot be read

- **Given** the task names an existing file that cannot be opened
- **When** tasks are prepared
- **Then** "Failed to read task file" is shown with the reason, and the task's own text is used

### Requirement: Settings table before the run

The system SHALL clear the screen and show the DraCode banner and a table with provider, type, working directory, interactive mode, verbose, max iterations and model depth before any task runs. The default response is added when interactive mode is off and one is set.

#### Scenario: Depth label

- **Given** a model depth of 7
- **When** the table is shown
- **Then** it reads `7 (Deep)`; 3 or less reads Quick and 4 to 6 reads Balanced

### Requirement: Tasks run one after another

The system SHALL run tasks in order, each with a new general coding agent that knows nothing of the earlier tasks' conversations. All tasks share the same settings and working directory.

#### Scenario: Second task

- **Given** two tasks
- **When** the first has ended
- **Then** the second starts under a "Task 2/2" heading, showing at most its first 100 characters as a preview, with a fresh conversation

### Requirement: A thrown error does not stop later tasks

The system SHALL report a task whose run throws an error as "Task N failed:" with the message, and go on with the next task.

#### Scenario: No iterations allowed

- **Given** two tasks and `--max-iterations=0`
- **When** the tasks run
- **Then** each is reported as failed with a message saying a run needs at least one iteration

### Requirement: Completion message

The system SHALL print "Task N completed successfully" whenever the run ends without throwing, including after a failed model call, an unconfigured provider or reaching the iteration limit. Those causes are shown only as error or warning lines above it.

#### Scenario: Provider without a key

- **Given** the OpenAI client is used with no API key
- **When** a task runs
- **Then** "Provider 'OpenAI' is not properly configured." is shown, followed by "Task 1 completed successfully"

### Requirement: Closing line and exit code

The system SHALL end with "All Tasks Complete (N/N)", N being the number of tasks, and exit code 0, whether or not tasks failed.

#### Scenario: One of two failed

- **Given** two tasks of which one was reported as failed
- **When** the run ends
- **Then** the last line reads "All Tasks Complete (2/2)" and the exit code is 0

### Requirement: What verbose output adds

The system SHALL show tool calls, tool results, errors and the final answer in every mode, and show iteration headings, stop reasons and the agent's text between tool calls only when verbose is on.

#### Scenario: Quiet run with tools

- **Given** the program was started with `--quiet`
- **When** the agent calls a tool and then answers
- **Then** the tool call, its result and the final answer are shown, with no "ITERATION" heading or "Stop reason:" line

### Requirement: Tool results shown shortened and coloured

The system SHALL show at most the first 500 characters of a tool's result, followed by "..." when cut, in red when the shown text contains "Error:" in any letter case and in green otherwise.

#### Scenario: Harmless text with the word

- **Given** the agent reads a file whose first lines contain "error: none"
- **When** the result is shown
- **Then** its panel is red although the tool succeeded

### Requirement: Agent questions in interactive mode fail

The system SHALL offer the agent the `ask_user` tool in interactive mode, but answer every call with an error instead of asking the person: showing the question's announcement fails before the input prompt is reached.

#### Scenario: Agent asks a question

- **Given** interactive mode is on
- **When** the agent calls `ask_user` with a question
- **Then** the person is not asked, and the agent gets "Error: getting user input failed: Could not find color or style 'prompt'."

### Requirement: Agent questions in non-interactive mode

The system SHALL answer the agent's `ask_user` calls with the default prompt response when interactive mode is off and one is set. With none set, `ask_user` is not offered to the agent.

#### Scenario: Default response set

- **Given** the program was started with `--no-interactive --default-prompt-response=yes`
- **When** the agent calls `ask_user`
- **Then** it gets "yes" at once, and the terminal shows "[Non-Interactive] Auto-responding to:" with the question

### Requirement: Text shown to the person

The system SHALL offer the agent the `display_text` tool only in interactive mode, and show its text in a panel. When the message has more than one line, the first line becomes the panel's heading.

#### Scenario: Titled text

- **Given** interactive mode is on
- **When** the agent calls `display_text` with title "Summary" and a text
- **Then** a panel headed "Summary" shows the text

### Requirement: Nothing kept between runs

The system SHALL save no conversation, choice or result of its own; only what the agent's tools change on disk remains after the program ends.

#### Scenario: Second start

- **Given** a run in which the person picked a provider and modes
- **When** the program is started again with the same arguments
- **Then** the same questions are asked again and the agent remembers nothing of the earlier run
