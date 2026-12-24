---
area: question-chain
generated-at: 5e2e4497096bd3752a245baeea0dad049e6a5f11
generated-on: 2026-12-23
sources:
  - DraCode.KoboldLair.Server/Services/DecisionNotifications.cs
  - DraCode.KoboldLair/Agents/QuotedAnswerAgent.cs
  - DraCode.KoboldLair/Agents/Tools/AskHumanTool.cs
  - DraCode.KoboldLair/Agents/Tools/PendingDecisionsTool.cs
  - DraCode.KoboldLair/Agents/Tools/ProjectDecisionsTool.cs
  - DraCode.KoboldLair/Data/Entities/PendingDecisionEntity.cs
  - DraCode.KoboldLair/Data/Repositories/Sql/SqlPendingDecisionRepository.cs
  - DraCode.KoboldLair/Models/Tasks/AgentAnswerReview.cs
  - DraCode.KoboldLair/Models/Tasks/AskHumanQuestion.cs
  - DraCode.KoboldLair/Models/Tasks/HumanAnswer.cs
  - DraCode.KoboldLair/Models/Tasks/PendingDecision.cs
  - DraCode.KoboldLair/Models/Tasks/PendingDecisionNotification.cs
  - DraCode.KoboldLair/Models/Tasks/QuestionLevel.cs
  - DraCode.KoboldLair/Orchestrators/DecisionParking.cs
  - DraCode.KoboldLair/Services/DecisionDesk.cs
  - DraCode.KoboldLair/Services/DragonLevel.cs
  - DraCode.KoboldLair/Services/OverseerLevel.cs
  - DraCode.KoboldLair/Services/QuestionChain.cs
  - DraCode.KoboldLair/Services/QuotedAnswerLevel.cs
  - DraCode.KoboldLair/Services/SupervisorLevel.cs
shaped-by: [FEATURE-026, FEATURE-027, FEATURE-028, FEATURE-029, FEATURE-030, FEATURE-031, FEATURE-078]
shaped-by-derived: true
shaped-by-unresolved: 39
---

# Question chain and pending decisions

## Purpose

When a Kobold or the project's analyzer (Wyvern) cannot settle something, its question climbs the agent hierarchy: Drake, Wyvern, Dragon, then the person. Agents answer only by quoting what they own; anything else becomes a stored decision that a person answers from a card or the Dragon chat. This area covers asking, the climb, the stored decisions, the person's answer, the review of agents' answers, and how a resumed task hears the result. Kobolds, the project analysis, the escalation gate and the web client's decision cards depend on it.

## Requirements

### Requirement: Question contents are checked before asking

The system SHALL refuse an `ask_human` call that has no question, no options while forbidding free text, repeated options, a question over 1,000 characters, more than 10 options, an option over 200 characters, or a context over 2,000 characters. The reply starts with `Error:` and names the problem, and nothing is stored.

#### Scenario: Too many options

- **Given** a Kobold on a plan run
- **When** it calls `ask_human` with 11 distinct options
- **Then** the reply is "Error: offer at most 10 options of up to 200 characters each."
- **And** no decision is stored and the task is not parked

#### Scenario: Free text default

- **Given** a call that leaves out `allow_free_text`
- **When** the question has no options
- **Then** free text is accepted; when the question has options, free text is not accepted

### Requirement: Every question carries a recommended answer

The system SHALL refuse a question without a recommended answer and a one-line reason of at most 300 characters. The recommendation must be an answer the question itself accepts and must not match two options; it is stored as the matching option's full text.

#### Scenario: Recommendation is not an option

- **Given** a question with options "PostgreSQL" and "SQLite" and no free text
- **When** the Kobold recommends "MongoDB"
- **Then** the reply is an error saying `recommended` must be one of the options, listed with their numbers

#### Scenario: Reason missing

- **Given** a question with a valid `recommended`
- **When** `recommended_because` is empty
- **Then** the call is refused with "recommended_because is required: one line saying why."

### Requirement: Questions climb the hierarchy once, upwards

The system SHALL offer a question to each level above its asker, in the order Supervisor (Drake), Overseer (Wyvern), Dragon, Person, and stop at the first level that answers. A Kobold's question starts at the Supervisor; a project analysis question starts at Dragon.

#### Scenario: Wyvern answers a Kobold's question

- **Given** a Kobold's question that Drake cannot settle and Wyvern can
- **When** it is asked
- **Then** Wyvern's answer is used and neither Dragon nor the person is asked

#### Scenario: Analysis question

- **Given** a question returned by the project's analysis
- **When** it is asked
- **Then** only Dragon's level is tried before the person

### Requirement: A failing level passes the question on

The system SHALL treat a level that fails, or gives no usable answer, as one that cannot answer: the question goes to the next level and finally to the person.

#### Scenario: Wyvern's level throws an error

- **Given** Wyvern's level fails with an error on a question
- **When** a Kobold's question reaches it
- **Then** the failure is logged and Dragon's level is asked next

### Requirement: Drake answers from the task's own sources

The system SHALL let the Supervisor level answer only from the task's title and description, its saved plan's steps, the project's constraints and exclusions, and the answers already given to this task or, by a person, to the tasks it depends on. It never answers a question about the whole project.

#### Scenario: Constraint settles the question

- **Given** a project constraint "Use SQLite only"
- **When** a Kobold asks which database to use
- **Then** Drake may answer by quoting that constraint, and the task keeps running

#### Scenario: No Drake holds the task

- **Given** no live Drake holds the question's task
- **When** the Supervisor level is asked
- **Then** it gives no answer and the question goes up

### Requirement: Wyvern answers from the project's documents

The system SHALL let the Overseer level answer only from the `specification.md` and `analysis.md` in the project's folder, the project's answered decisions and its features' decision ledgers. With none of these present it gives no answer.

#### Scenario: Specification covers the question

- **Given** a specification saying "Dates are shown as DD.MM.YYYY"
- **When** a question about the date format reaches Wyvern's level
- **Then** Wyvern may answer by quoting that line

### Requirement: Dragon answers from the specification and decisions

The system SHALL let Dragon's level answer only from the project's specification file, the project's answered decisions and its features' decision ledgers. It is the last agent level before the person.

#### Scenario: Specification is silent

- **Given** neither the specification nor any recorded decision settles the question
- **When** Dragon's level is asked
- **Then** it gives no answer and the question reaches the person

### Requirement: An agent's answer must quote its source

The system SHALL drop an agent's answer unless it comes with a quote found in that level's sources and is an answer the question accepts. The quote is compared ignoring letter case, whitespace differences and surrounding quotation marks and full stops. A dropped answer sends the question up.

#### Scenario: Invented quote

- **Given** an agent's reply quoting "Use Redis for caching", which appears nowhere in its sources
- **When** the reply is checked
- **Then** the answer is dropped and the next level is asked

#### Scenario: Answer is not an option

- **Given** a question with options "Yes" and "No" and no free text
- **When** an agent answers "Probably" with a real quote
- **Then** the answer is dropped and the next level is asked

### Requirement: A repeated question is answered from the record

The system SHALL answer a question whose text equals one already answered in a level's sources with that earlier answer, without a model call, provided the new question accepts it. The comparison ignores letter case, whitespace differences and surrounding quotation marks and full stops. At Wyvern's and Dragon's levels the oldest matching answer is used.

#### Scenario: Same question from another task

- **Given** a person answered "Which locale?" with "Slovak" for one task of the project
- **When** another task's question "which locale?" reaches Wyvern's level
- **Then** it is answered "Slovak", with the reason that the same question was answered before

#### Scenario: Earlier answer no longer fits

- **Given** the new question offers only "Czech" and "English"
- **When** the earlier answer is "Slovak"
- **Then** the record is not used, and the level tries its model instead

### Requirement: The person is told when their answer defines the specification

The system SHALL add "The specification does not cover this, so your answer defines it." to the context of a question that Dragon's level passed on to the person.

#### Scenario: Question reaches the person through Dragon

- **Given** a Kobold's question with the context "The mockup shows both"
- **When** no level answers it
- **Then** the card's context is "The mockup shows both The specification does not cover this, so your answer defines it."

### Requirement: A person's definition is written into the specification

The system SHALL append a person's answer to a question that passed Dragon's level to the specification as "- question — answer" under "## Definitions", adding that heading when missing. A level hears only answers given above it, so an agent's answer adds no line.

#### Scenario: Person answers after Dragon declined

- **Given** an open question whose path is Supervisor, Overseer, Dragon, Person
- **When** the person answers it
- **Then** the specification gains one line with the question and the answer under "## Definitions"

#### Scenario: Drake's answer overturned

- **Given** a question answered at Drake's level, so Dragon never saw it
- **When** the person overturns that answer
- **Then** nothing is written into the specification

### Requirement: An agent's answer continues the task at once

The system SHALL return an answer given by a level to the asking Kobold in the same `ask_human` call, naming the level and the decision id. The task is not parked. The question is stored as an answered decision with the level, its reason and its answer.

#### Scenario: Dragon settles the question

- **Given** a Kobold's question that Dragon's level can answer
- **When** the Kobold calls `ask_human`
- **Then** the reply reads "Answered (decision <id>) by the Dragon, who could settle it: <answer>. Continue with this answer."
- **And** the run goes on

### Requirement: A question for the person parks the task

The system SHALL store a question no level answered as an open decision, move the task to the status awaiting a human decision, raise a card, and end the asking run after its current turn rather than in the middle of it.

#### Scenario: Nobody above can answer

- **Given** a Kobold on a plan run
- **When** its question reaches the person
- **Then** the tool replies "Question sent (decision <id>). Your task is paused until a person answers; this run ends after this turn."
- **And** the task is parked on that decision

### Requirement: Asking can be refused

The system SHALL refuse a Kobold's question when the server keeps no decisions, the project does not let agents ask, the task has reached its question cap, or the task already waits on a person. The Kobold is told why, and to decide itself, record the assumption with `reflect` and continue.

#### Scenario: Cap reached

- **Given** a project with a cap of 2 questions per task and a task that has asked 2, one of them answered by an agent
- **When** its Kobold asks a third
- **Then** the reply is "Not asked: the question limit for this task (2) is reached. Decide yourself, record the assumption with reflect, and continue."

#### Scenario: No limits configured

- **Given** a project whose policy sets no cap, or whose policy cannot be read
- **When** a Kobold asks
- **Then** the question is allowed

### Requirement: Questions and outcomes are logged on the plan

The system SHALL write each accepted `ask_human` question and its outcome (parked, answered by a level, or refused) to the task's plan log, each as a single line, and save the plan.

#### Scenario: Parked question

- **Given** a plan run
- **When** a question is sent to the person
- **Then** the plan log holds the question with its options and context, then "→ decision <id>, task parked"

### Requirement: Analysis questions belong to the whole project

The system SHALL store a project analysis question as a decision with an empty task id and no timeout, and raise a card for each. When no decision store exists or the project does not let agents ask, no question is stored.

#### Scenario: Question no level answers

- **Given** the analysis asks which markets the product serves
- **When** Dragon's level cannot answer
- **Then** an open project-level decision is stored that waits until it is answered

### Requirement: Decisions survive a restart and rule the task's state

The system SHALL keep decisions in the `pending_decisions` table and, whenever a Drake reloads its tasks, make the tasks agree with it: an open decision parks its task, and a parked task without one returns to the queue. A done or failed task is left as it is. If the decisions cannot be read, statuses stay unchanged for that cycle.

#### Scenario: Server stopped just after parking

- **Given** a decision was stored but the task file still says the task is unassigned
- **When** the server restarts and the task's Drake loads the file
- **Then** the task is parked on its decision again

### Requirement: Answers given while no Drake is running are applied later

The system SHALL accept an answer when no live Drake holds the task, store it, and have the task's Drake apply it on its next reload: a finished-work review is applied, "Handle it automatically" runs the escalation's automatic route, and any other answer returns the task to the queue.

#### Scenario: Escalation answered with no Drake

- **Given** a parked escalation whose Drake is not loaded
- **When** the person answers "Handle it automatically"
- **Then** the answer is recorded at once
- **And** the automatic route runs when the Drake next reloads the task

### Requirement: Oversized decisions are refused

The system SHALL refuse to store a decision whose question, escalation and proposal together exceed 256 KB, storing nothing rather than cutting it. A task that was to be parked on it is not parked, and the caller keeps its automatic path.

#### Scenario: Huge proposed plan

- **Given** a proposed change of 300 KB
- **When** the task is to be parked on it
- **Then** the decision is not stored and the task's status does not change

### Requirement: Typed answers are matched to an option

The system SHALL read a typed answer as an option by, in order, its exact text, its whole text in any letter case, its number from 1, or the start of its text ending at a word, and store the option's full text. Other text is accepted as typed only when free text is allowed or there are no options. An empty answer is never accepted.

#### Scenario: Start of an option

- **Given** options "Slovak (Ahoj!)" and "English (Hello!)"
- **When** the person answers "slovak"
- **Then** "Slovak (Ahoj!)" is stored as the answer

#### Scenario: Number out of range without free text

- **Given** the same two options and no free text
- **When** the person answers "3"
- **Then** the answer is refused and the question stays open

### Requirement: A refused answer explains itself

The system SHALL leave a question open when an answer is not accepted, and reply with the options numbered, saying either that the answer is not one of them or that it matches more than one.

#### Scenario: Ambiguous answer

- **Given** options "Dark theme" and "Dark blue" and no free text
- **When** the person answers "dark"
- **Then** the result is `InvalidAnswer`, and the message says it matches more than one option and lists both with numbers

### Requirement: A decision is resolved once

The system SHALL let only the first answer or timeout resolve a decision. A later answer changes nothing and is reported as already answered or timed out.

#### Scenario: Answer after a timeout

- **Given** a decision that has timed out
- **When** the person answers it
- **Then** the result is `AlreadyResolved` with "This decision was already answered or timed out; nothing changed."

### Requirement: An answer resumes the task

The system SHALL, when a person answers a question or escalation, record the answer on the decision and the task's plan log and return the task to the queue. "Handle it automatically" on an escalation runs its automatic route instead of recording instructions.

#### Scenario: Question answered

- **Given** a task parked on a question, held by a live Drake
- **When** the person answers
- **Then** the result is `Resolved` with "the task will resume with your answer"
- **And** the plan log gains "Human decision: <answer>" and the task is unassigned, ready to be picked up

### Requirement: A decision past its timeout falls back

The system SHALL resolve an open decision whose timeout has passed as timed out: an escalation takes its automatic route, a proposed change is applied, and the task leaves its parked state. A decision without a timeout waits until it is answered. Only the Drake holding the task expires its decision.

#### Scenario: Question unanswered

- **Given** a question with a 60-minute timeout, asked 61 minutes ago, whose task a live Drake holds
- **When** decisions are next checked
- **Then** it is recorded as timed out with no answer and the task returns to the queue

### Requirement: Decision cards describe the answer expected

The system SHALL raise a `decision_required` project notification for each new decision, carrying its id, task, source, question, context, timeout, recommendation and a response schema: kind `choice` or `text`, the options, and whether free text is allowed.

#### Scenario: Escalation card

- **Given** a task parked on an escalation
- **When** its card is raised
- **Then** the options are "Handle it automatically" and "Resume with my instructions", free text is allowed, and there is no recommendation

#### Scenario: Open question card

- **Given** a question without options
- **When** its card is raised
- **Then** the schema kind is `text` and free text is allowed

### Requirement: Resolving a decision retires its card

The system SHALL, when a decision is answered or times out, mark its unread `decision_required` notifications read and raise `decision_resolved`. That notification is itself marked read for an answer and stays unread for a timeout.

#### Scenario: Timeout

- **Given** an unread decision card
- **When** the decision times out
- **Then** the card is marked read and an unread `decision_resolved` notification appears

### Requirement: Open decisions are offered again on every connect

The system SHALL send a `/dragon` client, on each `client_ready`, one card per open decision and per agent answer awaiting review in the projects the user can see, oldest first, read from the decision store.

#### Scenario: Notification already read

- **Given** an open decision whose notification was marked read
- **When** the user reconnects
- **Then** its card is sent again

### Requirement: Decisions outside the caller's projects read as unknown

The system SHALL answer an attempt on a decision in a project the caller cannot see exactly as for an id that does not exist: `NotFound`, with nothing changed.

#### Scenario: Another user's decision

- **Given** a decision in a project owned by someone else, and a caller who is not an admin
- **When** the caller answers it by id
- **Then** the result is `NotFound` with "There is no decision <id> in your projects; nothing changed."

### Requirement: Decisions can be handled from the Dragon chat

The system SHALL offer a `pending_decisions` tool that lists the user's open decisions with their context, accepted answers, recommendation and timeout, answers one by id, or accepts recommendations.

#### Scenario: Nothing open

- **Given** no open decision in the user's projects
- **When** the tool lists
- **Then** it replies "No open decisions: no agent is waiting on an answer."

#### Scenario: Answer without an id

- **Given** an open decision
- **When** the tool is asked to answer without `decision_id`
- **Then** nothing changes and it asks for the id

### Requirement: Recommendations can be accepted in one action

The system SHALL answer one named decision, or every open decision that has a recommendation when none is named, with the recommended answer. Decisions without a recommendation stay open.

#### Scenario: Accept all

- **Given** two questions with recommendations and one open escalation
- **When** all recommendations are accepted
- **Then** both questions are answered with their recommendations and the escalation stays open

#### Scenario: Named decision without a recommendation

- **Given** an open escalation
- **When** its recommendation is accepted by id
- **Then** the reply is "This decision has no recommended answer; answer it yourself."

### Requirement: Agents' answers are offered for review

The system SHALL offer the person each answer an agent gave on their behalf, as a card saying who answered, what and why, with "Keep the agent's answer" as the first and recommended option, then the question's own options. It is offered until the person keeps or overturns it, once, and the task does not wait for it.

#### Scenario: Keeping the answer

- **Given** an answer from Wyvern awaiting review
- **When** the person chooses "Keep the agent's answer" or repeats the agent's answer
- **Then** the answer stands and the card is retired

#### Scenario: Reviewed twice

- **Given** an answer already kept
- **When** the person reviews it again
- **Then** nothing changes and no second review is recorded

### Requirement: Overturning a task's answer reopens the task

The system SHALL, when a person overturns an agent's answer on a task, store theirs as the resolution, keep the agent's beside it, and revise the task's plan to follow it. A task not running, a done one included, returns to the queue; a running task keeps running and a parked one stays parked.

#### Scenario: Task already done

- **Given** a done task whose question Drake answered "SQLite"
- **When** the person overturns it with "PostgreSQL"
- **Then** the task is unassigned again and its plan is sent for revision with both answers named

#### Scenario: No Drake holds the task

- **Given** the task's Drake is not loaded
- **When** the answer is overturned
- **Then** the task is reopened in its file, and its plan is revised before its next run

### Requirement: Overturning a project answer re-runs the analysis only before work starts

The system SHALL, when a person overturns an agent's answer to a project-level question, restart the project's analysis if every task is unassigned. Otherwise it records the answer for later runs and reports how many tasks had started.

#### Scenario: Work already started

- **Given** a project with 3 tasks past unassigned
- **When** the person overturns Dragon's answer to an analysis question
- **Then** the answer is recorded, no task is redone, and the reply says 3 task(s) had already started

### Requirement: A resumed task hears its answers as from their author

The system SHALL give a task's next run its answered and timed-out decisions, oldest first, each opening with "[Human answer — decision <id>]". The text says whether a person answered, which agent answered, that a person overturned an agent's answer, or that nobody answered in time.

#### Scenario: Timed-out question

- **Given** a question that timed out
- **When** the task runs again
- **Then** the Kobold reads "no answer, timed out" and is told to decide itself, record the assumption with `reflect` and continue

### Requirement: Dependent tasks hear a person's words

The system SHALL also give a task what a person wrote for every task it depends on, directly or through others and in any area, naming the task that asked. Timeouts, a bare "Handle it automatically", a bare "Resume with my instructions", a bare approval and agents' answers not overturned are left out.

#### Scenario: Answer given two tasks earlier

- **Given** task C depends on B, B depends on A, and a person answered a question asked by A
- **When** C runs
- **Then** its Kobold reads that answer, is told it was A's question, and is told not to ask it again

### Requirement: A task is held when its answers cannot be read

The system SHALL not start a Kobold for a task whose stored answers cannot be read; the task waits for a later cycle.

#### Scenario: Database error

- **Given** the decision store fails while a ready task's answers are read
- **When** the task's Drake tries to start it
- **Then** no Kobold is started and the task stays in the queue

### Requirement: Wyvern can read the project's decisions

The system SHALL give Wyvern a read-only `project_decisions` tool that lists all of the project's decisions, oldest first, each with its scope (project or task) and whether it is answered (with the answer), timed out or open.

#### Scenario: No decisions

- **Given** a project with no decisions
- **When** Wyvern calls the tool
- **Then** it returns "No decisions recorded for this project."

### Requirement: Decisions are kept for the project's life

The system SHALL keep resolved decisions until the project is deleted, and remove all of the project's decisions, open and resolved, with it.

#### Scenario: Project deleted

- **Given** a cancelled project with 5 decisions
- **When** the project is deleted
- **Then** all 5 decisions are removed
