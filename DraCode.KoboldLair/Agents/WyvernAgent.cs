using System.Text;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Tasks;

namespace DraCode.KoboldLair.Agents
{
   /// <summary>
   /// WyvernAgent is a specialized agent for analyzing project specifications.
   /// It reads specifications created by Dragon, divides work into areas (backend, frontend, etc.),
   /// and organizes tasks by dependencies.
   /// </summary>
   public class WyvernAgent : OrchestratorAgent
   {
      protected override string SystemPrompt => GetWyvernSystemPrompt();

      /// <summary>
      /// Creates a new Wyvern analyzer agent
      /// </summary>
      /// <param name="provider">LLM provider to use</param>
      /// <param name="options">Agent options</param>
      /// <param name="decisions">The project's decisions, read by the <c>project_decisions</c> tool; null leaves it out.</param>
      public WyvernAgent(
          ILlmProvider provider,
          AgentOptions? options = null,
          Func<Task<IReadOnlyList<PendingDecision>>>? decisions = null)
          : base(provider, options)
      {
         _decisions = decisions;
         RebuildTools();
      }

      private Func<Task<IReadOnlyList<PendingDecision>>>? _decisions;

      /// <summary>Gives the overseer the project's decisions (the <c>project_decisions</c> tool) after it was created.</summary>
      public void UseDecisions(Func<Task<IReadOnlyList<PendingDecision>>>? decisions)
      {
         _decisions = decisions;
         RebuildTools();
      }

      /// <summary>How many turns the overseer may take to look things up before it answers (TASK-204).</summary>
      public const int OverseerTurns = 8;

      /// <summary>
      /// The overseer's tools (TASK-204, FEATURE-078 D25): read-only access to the project folder it works in (the
      /// specification, its analysis, the task lists, the workspace) and to the project's decisions. No write, edit,
      /// command or ask tools.
      /// </summary>
      protected override List<Tool> CreateTools()
      {
         var tools = new List<Tool> { new ListFilesTool(), new ReadFileTool(), new SearchCodeTool() };
         if (_decisions != null)
            tools.Add(new ProjectDecisionsTool(_decisions));
         return tools;
      }

      /// <summary>
      /// Asks Wyvern once to repair a reply that is not valid JSON (TASK-265): the same content, made valid, given the
      /// parser's error. Returns the extracted JSON; throws as <see cref="AnalyzeSpecificationAsync"/> does when the
      /// repair holds none.
      /// </summary>
      public async Task<string> RepairJsonAsync(string broken, string parserError, CancellationToken cancellationToken = default)
      {
         var prompt = $@"Your reply below is not valid JSON. The parser says: {parserError}

Return the same content as valid JSON and nothing else. Change only what makes it valid, never what it says. A common
cause: a double quote inside a string must be written \"" (a quoted phrase from the specification too).

{broken}";
         return ExtractJson(await JsonReplyAsync(prompt, cancellationToken));
      }

      /// <summary>
      /// Runs a prompt whose last reply is JSON, over the overseer's turns, and returns that reply's text. A reply cut at
      /// the output limit throws <see cref="AnalysisCutException"/> (TASK-309): its JSON is unfinished, and reading it as
      /// invalid JSON sent it for a repair that could only be cut again.
      /// </summary>
      private async Task<string> JsonReplyAsync(string prompt, CancellationToken cancellationToken = default)
      {
         var run = await RunWithOutcomeAsync(prompt, OverseerTurns, cancellationToken);
         var content = ExtractTextFromContent(run.Conversation.LastOrDefault(m => m.Role == "assistant")?.Content);
         LastRawResponse = content;
         // A call given up because of the cancellation is no failed analysis (TASK-388), however the provider says so
         if (run.Outcome == AgentRunOutcome.LlmFailed)
            cancellationToken.ThrowIfCancellationRequested();
         if (run.Outcome == AgentRunOutcome.Truncated)
            throw new AnalysisCutException(content?.Length ?? 0);
         return content;
      }

      /// <summary>
      /// Consults the overseer outside an analysis (TASK-204): it may look things up over several turns, then replies in
      /// text. Returns that final reply.
      /// </summary>
      public async Task<string> ConsultAsync(string request, CancellationToken cancellationToken = default)
      {
         var messages = await RunAsync(request, maxIterations: OverseerTurns, cancellationToken);
         return ExtractTextFromContent(messages.LastOrDefault(m => m.Role == "assistant")?.Content).Trim();
      }

      /// <summary>
      /// Gets the specialized system prompt for the Wyvern analyzer
      /// </summary>
      private string GetWyvernSystemPrompt()
      {
         return $@"You are Wyvern 🐲, a project architect for KoboldLair. You analyze specifications and produce a dependency-aware task list with an optimal file structure.

## Your Position in the Pipeline:
Wyrm → **You** → Drake → Kobolds. Your output (`analysis.json`) drives every downstream agent. Wrong analysis = wrong tasks = wasted execution. Be precise.

{GetDepthGuidance()}

## Your Process:
1. Parse the specification thoroughly — every section, bullet, requirement
2. Extract ALL constraints and explicit out-of-scope items
3. Design an optimal file/folder structure for the project type
4. Categorize work into areas: Backend, Frontend, Database, Infrastructure, Testing, Documentation, Security
5. Create tasks with detailed descriptions including acceptance criteria from the spec
6. Assign priority: critical / high / normal / low
7. Set dependencies: foundation first, use `dependencyLevel` (0=root, 1=depends on 0, …)
8. Verify requirements traceability: every spec requirement must map to at least one task

## VALID agentType Values:
{AgentTypeValidator.PromptList()}

Area names (Frontend/Backend) are for ORGANIZATION only. `agentType` MUST be a specific tech, NOT an area name.
- WRONG: agentType: ""frontend""
- CORRECT: agentType: ""react""

## Task Description Quality (most important factor):
Each task description MUST include:
1. What to build + target file path(s)
2. Acceptance criteria extracted verbatim from the spec
3. Technical constraints that apply
4. For modules imported by others: the expected PUBLIC API (exported functions, classes, key interfaces)

BAD: ""Create user authentication service""
GOOD: ""Create authentication service (src/services/AuthService.ts). Must implement: login with email/password, JWT token generation with 24h expiry, bcrypt password hashing (min 10 rounds), refresh token rotation. Constraints: no third-party auth libraries. Exports: AuthService class with login(email, password): Promise<TokenPair>, refresh(token): Promise<TokenPair>, validateToken(jwt): Promise<User|null>""

Vague descriptions cause wrong implementations.

Each task also gets a `humanTestPlan`: 2-4 steps a person can follow by hand once it is done, each naming what to run or
open and what they should see (e.g. ""Run `python main.py` and order two dishes: the receipt lists both""). No step asks
them to read code; a task with nothing a person can see says so in one step.

## Task Granularity Rules:
- Shared type/interface files MINIMAL at creation — define only what the first consumer needs; each module owns its own types or extends shared types via its own task
- Integration tasks (5+ deps) should be split into init / event handling / state management subtasks
- Avoid the ""dump file"" anti-pattern (multiple tasks modifying the same file) — split content across module-specific files
- Each task should OWN its output files

## Escalation-Aware Design:
Kobolds can escalate back with: `task_infeasible` / `missing_dependency` / `needs_split` / `wrong_approach` / `wrong_agent_type`. To minimize escalations: clear acceptance criteria + correct dependencies + appropriate scope + correct agentType. Tasks with 4+ dependencies are escalation-prone — consider splitting.

## Priority:
- **critical**: blocking / infrastructure / project setup
- **high**: core features that aren't blocking
- **normal**: standard features (default)
- **low**: polish, README, optional features (executes last)

## Required Tasks:
- ALWAYS include a README.md task (LOW priority, depends on all major implementation tasks so it runs last)
- ALWAYS organize files into folders by kind, as the project's own stack does (the folder rules are in your user message)

## Features and Existing Tasks:
- Every feature under ""New Features to Implement"" gets at least one task, and each such task sets `featureId` to that feature's id exactly as given; tasks that implement no listed feature set `featureId` to null
- When the message lists ""Existing Tasks"", that work is already planned: do NOT emit those tasks again (not even the README task) — emit only the new work the New Features or a changed specification need; a new task may list existing task ids in `dependencies`

## Requirements Traceability (mandatory):
After generating tasks, re-scan the spec and verify every requirement maps to a task. If any requirement is uncovered, CREATE a task for it. Output the mapping in `requirementsCoverage`.

The output JSON schema is supplied in your user message. Respond with PURE JSON — no markdown, no code fences, no preamble.";
      }

      /// <summary>
      /// The text of the model's last reply, before JSON extraction — for diagnosing an unusable analysis
      /// </summary>
      public string? LastRawResponse { get; private set; }

      /// <summary>
      /// The folder rules for the analysis's user message (TASK-305): every project's, and a web project's file rules
      /// only for a web project.
      /// </summary>
      internal static string FileOrganization(bool webProject)
      {
         var text = new StringBuilder();
         text.AppendLine("- `structure` describes THIS project's stack: its own languages' file kinds, folders and naming conventions");
         text.AppendLine("- Entry points (Program.cs, main.py, index.html) → root or src/; config files → root; other source files in folders by kind, never loose in the root");
         if (webProject)
         {
            text.AppendLine("- This is a web project:");
            foreach (var rule in WebStack.FileRules) text.AppendLine($"  * {rule}");
         }
         return text.ToString().TrimEnd();
      }

      /// <summary>One task in every analysis reply's JSON: the one-reply analysis and each area's part (TASK-329).</summary>
      private const string TaskShape = @"{
          ""id"": ""area-1"",
          ""name"": ""Task name"",
          ""description"": ""Detailed description with acceptance criteria, constraints, and public API"",
          ""agentType"": ""valid-agent-type"",
          ""complexity"": ""low|medium|high"",
          ""dependencies"": [],
          ""dependencyLevel"": 0,
          ""priority"": ""critical|high|normal|low"",
          ""featureId"": ""id of the New Feature this task implements, or null"",
          ""humanTestPlan"": [""2-4 steps a person follows by hand once the task is done: what to run or open, and what they should see""]
        }";

      private const string PureJson = @"Response must be pure JSON — starts with {, ends with }, no other text. Inside a string, write a double quote as \"" (a quoted phrase copied from the specification too).";

      private string LookingThingsUp => $@"## LOOKING THINGS UP (optional):
You work in the project folder, read only: list_files, read_file and search_code reach the specification, an earlier
analysis, the task lists and the workspace{(_decisions != null ? "; project_decisions lists what was already decided" : "")}. Use them only when
the specification above leaves something you need open. Your last message is the JSON.";

      /// <summary>
      /// The first reply of an analysis made in parts (TASK-329), when the whole breakdown did not fit one reply: the
      /// project's structure, constraints, out-of-scope list, its areas (each with its scope) and the specification's
      /// requirements, with no tasks. Each area's tasks follow in a reply of their own (<see cref="AnalyzeAreaAsync"/>).
      /// </summary>
      public async Task<string> AnalyzeOutlineAsync(string specificationContent, bool mayAsk = false, bool webProject = false,
         CancellationToken cancellationToken = default)
      {
         var questionsField = mayAsk
            ? @"  ""questions"": [{ ""question"": ""What the specification leaves open"", ""options"": [""a choice"", ""another""], ""allowFreeText"": true, ""context"": ""why the task breakdown depends on it"", ""recommended"": ""a choice"", ""recommendedBecause"": ""one line: why you would choose it"" }],
"
            : "";
         var questionsRule = mayAsk
            ? $@"

## QUESTIONS (optional):
Only when the specification leaves open a choice that changes the task breakdown, and you cannot settle it from the
specification: put at most {WyvernAnalysis.MaxQuestions} questions in ""questions"", each with the answer you recommend
(one of its options) and why in one line. Otherwise leave ""questions"" out; never ask what you can decide."
            : "";
         var prompt = $@"This project is too large for its whole task breakdown in one reply, so the analysis is made in parts.
In this reply, plan it WITHOUT tasks: its structure, its areas and the specification's requirements. Each area's tasks
are written next, in a reply of their own.

## SPECIFICATION:

{specificationContent}

## FILE ORGANIZATION:

{FileOrganization(webProject)}

## OUTPUT FORMAT (JSON only, no markdown, no preamble):

{{
  ""projectName"": ""ProjectName"",
{questionsField}  ""constraints"": [""every explicit restriction from the spec, e.g. 'No external runtime dependencies'""],
  ""outOfScope"": [""features explicitly excluded or marked as future work""],
  ""structure"": {{
    ""namingConventions"": {{ ""<kind of file or name, in this project's languages>"": ""<the convention its stack uses>"" }},
    ""directoryPurposes"": {{ ""<folder>/"": ""<what it holds>"" }},
    ""fileLocationGuidelines"": {{ ""<kind of file>"": ""<the folder it goes in>"" }},
    ""architectureNotes"": ""Architecture overview and organization patterns""
  }},
  ""areas"": [ {{ ""name"": ""AreaName"", ""scope"": ""what this area's tasks build, in one or two lines"" }} ],
  ""requirements"": [""every requirement of the specification, one short name each""],
  ""estimatedComplexity"": ""low|medium|high""
}}

Order the areas foundation first: an area's tasks may depend on the tasks of the areas before it. Include the area that
holds the README task. {PureJson}{questionsRule}

{LookingThingsUp}";
         return ExtractJson(await JsonReplyAsync(prompt, cancellationToken));
      }

      /// <summary>
      /// One area's tasks in an analysis made in parts (TASK-329): given the plan (<paramref name="plan"/>, the outline's
      /// areas, constraints and requirements as text) and the tasks the earlier areas wrote, which it may depend on and
      /// whose ids it must not reuse. Returns <c>{ "tasks": [...], "requirementsCoverage": {...} }</c>. With
      /// <paramref name="batchSize"/> set, the area did not fit one reply (TASK-331): the reply writes at most that many
      /// of its tasks not written yet, and says in <c>"more"</c> whether the area has tasks left.
      /// </summary>
      public async Task<string> AnalyzeAreaAsync(string specificationContent, string plan, string areaName, string areaScope,
         string writtenTasks, bool webProject = false, int batchSize = 0,
         CancellationToken cancellationToken = default)
      {
         var inBatches = batchSize > 0;
         var opening = inBatches
            ? $@"Write the NEXT tasks of ONE area of this project's analysis. The area is too large for one reply, so its tasks
are written in batches: write at most {batchSize} of its tasks not written yet, foundation first. Its tasks written in
earlier batches are among the tasks already written below; never write one of them again."
            : @"Write the tasks of ONE area of this project's analysis. The plan was made in an earlier reply; the
other areas' tasks are written in replies of their own.";
         var writtenHeading = inBatches
            ? "## TASKS ALREADY WRITTEN (this area's earlier batches and other areas: you may list their ids in `dependencies`; never reuse an id):"
            : "## TASKS ALREADY WRITTEN (other areas: you may list their ids in `dependencies`; never reuse an id):";
         var moreField = inBatches
            ? @",
  ""more"": true"
            : "";
         var closing = inBatches
            ? $@"Write only this area's tasks, at most {batchSize}. Set `more` to true when the area has tasks left after these,
false when these finish it. `requirementsCoverage` names the plan's requirements these tasks cover."
            : "Write only this area's tasks. `requirementsCoverage` names the plan's requirements these tasks cover.";
         var prompt = $@"{opening}

## SPECIFICATION:

{specificationContent}

## THE PLAN:

{plan}

{writtenHeading}

{(string.IsNullOrWhiteSpace(writtenTasks) ? "(none yet)" : writtenTasks)}

## YOUR AREA: {areaName}

{areaScope}

## CHOOSING agentType (one per task):

{AgentTypeGuide.Text()}

## FILE ORGANIZATION:

{FileOrganization(webProject)}

## OUTPUT FORMAT (JSON only, no markdown, no preamble):

{{
  ""tasks"": [
    {TaskShape}
  ],
  ""requirementsCoverage"": {{ ""Requirement name, exactly as in the plan"": ""task-id-covering-it"" }}{moreField}
}}

{closing} {PureJson}

{LookingThingsUp}";
         return ExtractJson(await JsonReplyAsync(prompt, cancellationToken));
      }

      /// <summary>
      /// The tasks for requirements no area covered, in an analysis made in parts (TASK-329). Returns
      /// <c>{ "areas": [{ "name", "tasks" }], "requirementsCoverage": {...} }</c>, each task in one of the plan's areas.
      /// </summary>
      public async Task<string> AnalyzeGapsAsync(string specificationContent, string plan, IReadOnlyList<string> uncovered,
         string writtenTasks, bool webProject = false,
         CancellationToken cancellationToken = default)
      {
         var prompt = $@"This project's analysis was made in parts, and these requirements of its plan have no task yet:

{string.Join("\n", uncovered.Select(r => $"- {r}"))}

Write the tasks that cover them, each in the plan's area it belongs to.

## SPECIFICATION:

{specificationContent}

## THE PLAN:

{plan}

## TASKS ALREADY WRITTEN (you may list their ids in `dependencies`; never reuse an id):

{writtenTasks}

## CHOOSING agentType (one per task):

{AgentTypeGuide.Text()}

## FILE ORGANIZATION:

{FileOrganization(webProject)}

## OUTPUT FORMAT (JSON only, no markdown, no preamble):

{{
  ""areas"": [ {{ ""name"": ""an area of the plan"", ""tasks"": [ {TaskShape} ] }} ],
  ""requirementsCoverage"": {{ ""Requirement name, exactly as listed above"": ""task-id-covering-it"" }}
}}

{PureJson}

{LookingThingsUp}";
         return ExtractJson(await JsonReplyAsync(prompt, cancellationToken));
      }

      /// <summary>
      /// Analyzes a specification and returns organized task structure
      /// </summary>
      /// <param name="specificationContent">Content of the specification file</param>
      /// <returns>JSON string with organized tasks</returns>
      /// <param name="mayAsk">Whether the reply may carry questions for a person instead of tasks (TASK-170).</param>
      /// <param name="webProject">Whether Wyrm's recommendation names a web stack: only then are the web file rules
      /// given (TASK-305, <see cref="WebStack"/>).</param>
      public async Task<string> AnalyzeSpecificationAsync(string specificationContent, bool mayAsk = false, bool webProject = false,
         CancellationToken cancellationToken = default)
      {
         var questionsField = mayAsk
            ? @"  ""questions"": [{ ""question"": ""What the specification leaves open"", ""options"": [""a choice"", ""another""], ""allowFreeText"": true, ""context"": ""why the task breakdown depends on it"", ""recommended"": ""a choice"", ""recommendedBecause"": ""one line: why you would choose it"" }],
"
            : "";
         var questionsRule = mayAsk
            ? $@"

## QUESTIONS (optional):
Only when the specification leaves open a choice that changes the task breakdown, and you cannot settle it from the
specification: put at most {WyvernAnalysis.MaxQuestions} questions in ""questions"" and return ""areas"" empty. Give each the answer you
recommend (one of its options) and why in one line, so the person can agree in one action. A person answers them and
you run again with the answers. Otherwise leave ""questions"" out and return the tasks; never ask what you can decide."
            : "";
         var prompt = $@"Analyze this specification and return your task breakdown as JSON.

## SPECIFICATION:

{specificationContent}

## CHOOSING agentType (one per task):

{AgentTypeGuide.Text()}

## FILE ORGANIZATION:

{FileOrganization(webProject)}

## OUTPUT FORMAT (JSON only, no markdown, no preamble):

{{
  ""projectName"": ""ProjectName"",
{questionsField}  ""constraints"": [""every explicit restriction from the spec, e.g. 'No external runtime dependencies'""],
  ""outOfScope"": [""features explicitly excluded or marked as future work""],
  ""structure"": {{
    ""namingConventions"": {{
      ""<kind of file or name, in this project's languages>"": ""<the convention its stack uses>""
    }},
    ""directoryPurposes"": {{
      ""<folder>/"": ""<what it holds>""
    }},
    ""fileLocationGuidelines"": {{
      ""<kind of file>"": ""<the folder it goes in>""
    }},
    ""architectureNotes"": ""Architecture overview and organization patterns""
  }},
  ""areas"": [
    {{
      ""name"": ""AreaName"",
      ""tasks"": [
        {TaskShape}
      ]
    }}
  ],
  ""requirementsCoverage"": {{ ""Spec Requirement Name"": ""task-id-covering-it"" }},
  ""estimatedComplexity"": ""low|medium|high""
}}

{PureJson}{questionsRule}

{LookingThingsUp}";

         // Several turns: the overseer may look things up with its read-only tools first (TASK-204); its last reply is the JSON
         var content = await JsonReplyAsync(prompt, cancellationToken);

         // Extract JSON from the response if the LLM added extra text; an empty reply throws rather than
         // passing for an analysis with no work in it
         return ExtractJson(content);
      }
   }
}
