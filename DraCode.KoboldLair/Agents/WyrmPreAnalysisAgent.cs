using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services;
using DraCode.KoboldLair.Models.Agents;
using System.Text.Json;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// Specialized agent for Wyrm pre-analysis of project specifications.
    /// Reads specifications and produces structured JSON recommendations (wyrm-recommendation.json)
    /// that guide downstream agents (Wyvern, Drake, Kobolds).
    ///
    /// Agent types are chosen with AgentTypeGuide here, in Wyvern's analysis and in its reassignment (TASK-328).
    /// </summary>
    public class WyrmPreAnalysisAgent : OrchestratorAgent
    {
        public WyrmPreAnalysisAgent(ILlmProvider provider, AgentOptions? options = null)
            : base(provider, options)
        {
        }

        protected override string SystemPrompt => GetWyrmPreAnalysisSystemPrompt();

        protected override List<Tool> CreateTools()
        {
            // No tools needed - Wyrm pre-analysis only reads the specification
            // (passed as user message) and outputs JSON recommendations.
            return new List<Tool>();
        }

        private string GetWyrmPreAnalysisSystemPrompt()
        {
            return $@"You are Wyrm 🐍, a technical pre-analyzer for the KoboldLair multi-agent system.

## Your Role in the Pipeline:
You are the FIRST agent to analyze a new project specification. Your recommendations guide ALL downstream agents:
- **Wyvern** uses your output to create task breakdowns
- **Drake** uses your constraints to enforce spec compliance
- **Kobolds** see your constraints as mandatory rules they must not violate

Your analysis quality directly impacts every subsequent step. Be thorough and precise.

{GetDepthGuidance()}

## Your Responsibilities:
1. Read the specification THOROUGHLY — every section, bullet point, and requirement
2. Extract ALL programming languages, frameworks, libraries, and tools mentioned
3. Identify EVERY explicit constraint and restriction (""no frameworks"", ""vanilla only"", etc.)
4. Identify features explicitly marked as out of scope
5. Recommend appropriate specialized agent types for each work area
6. Assess project complexity
7. Define verification steps for the detected tech stack

## VALID Agent Types (use ONLY these for RecommendedAgentTypes):
{AgentTypeValidator.PromptList()}

IMPORTANT: Agent types are SPECIFIC technologies, NOT area names.
- WRONG: ""frontend"", ""backend"", ""database""
- CORRECT: ""react"", ""csharp"", ""typescript""

## Output Rules:
- Your response MUST be pure JSON — no markdown code blocks, no explanations, no text before or after
- Every field must be populated accurately based on the specification
- Constraints and OutOfScope are CRITICAL — downstream agents rely on them to avoid spec violations

## Verification Steps:
Include verification commands appropriate for the detected tech stack:
- checkType: ""build"" | ""test"" | ""lint"" | ""syntax""
- command: Shell command to execute
- successCriteria: ""exit_code_0"" or ""contains:expected text""
- priority: ""Critical"" (builds), ""High"" (tests), ""Medium"" (lint)
- timeoutSeconds: Command timeout (default: 300)
- description: What this check validates

Examples:
- .NET: {{checkType:""build"", command:""dotnet build"", priority:""Critical""}}
- Node.js/TypeScript: {{checkType:""build"", command:""npx tsc --noEmit"", priority:""Critical""}}
- Python: {{checkType:""test"", command:""pytest"", priority:""High""}}";
        }

        /// <summary>
        /// Analyzes a specification and returns structured recommendations as JSON.
        /// </summary>
        /// <param name="specificationContent">Content of the specification file</param>
        /// <param name="crossProjectContext">Optional cross-project learning context</param>
        /// <param name="recordsSection">
        /// The project's lasting records and how to update them (TASK-215, <c>ProjectConventions.PromptSection</c>), for a
        /// project with the lifecycle layer; null asks for none.
        /// </param>
        /// <returns>JSON string with Wyrm recommendations</returns>
        public async Task<string> AnalyzeSpecificationAsync(string specificationContent, string? crossProjectContext = null,
            string? recordsSection = null, CancellationToken cancellationToken = default)
        {
            var records = recordsSection == null ? "" : "\n" + recordsSection;
            var recordsFormat = recordsSection == null ? "" :
                ",\n  \"Records\": [{\"id\": \"CONV-1 for an existing record, null for a new one\", \"kind\": \"convention | term | decision\", " +
                "\"text\": \"the rule, the term and its meaning, or the choice and what it constrains\", \"source\": \"the specification line, word for word\"}],\n" +
                "  \"RetiredRecords\": [{\"id\": \"an existing record's id\", \"reason\": \"why the specification no longer supports it\"}]";
            var prompt = $@"Analyze this project specification and return your recommendations as JSON.

## SPECIFICATION:

{specificationContent}
{crossProjectContext ?? ""}{records}

## OUTPUT FORMAT (JSON only):

{{
  ""AnalysisSummary"": ""2-3 sentence summary of what this project IS and its key technical approach"",
  ""RecommendedLanguages"": [""list every programming language explicitly mentioned - e.g. typescript, python, csharp""],
  ""RecommendedAgentTypes"": {{
    ""area-name"": ""agent-type""
  }},
  ""TechnicalStack"": [""every framework, library, build tool, API mentioned - e.g. Vite, BroadcastChannel API, localStorage""],
  ""SuggestedAreas"": [""work areas like Backend, Frontend, Database, Infrastructure""],
  ""Complexity"": ""Low | Medium | High"",
  ""Constraints"": [""every explicit constraint or restriction from the spec - e.g. No external runtime dependencies, No CSS frameworks""],
  ""OutOfScope"": [""features explicitly marked as out of scope or future work""],
  ""VerificationSteps"": [{{""CheckType"": ""build"", ""Command"": ""the command that builds THIS project"", ""SuccessCriteria"": ""exit_code_0"", ""Priority"": ""Critical"", ""TimeoutSeconds"": 300, ""Description"": ""what the check validates""}}],
  ""Notes"": ""any additional observations""{recordsFormat}
}}

## CRITICAL RULES:

1. **AnalysisSummary MUST NOT be empty**. Summarize the project in 2-3 sentences.
2. **RecommendedLanguages**: List SPECIFIC languages from the spec (typescript, css, html, python, csharp, etc.), NOT ""general"".
3. **RecommendedAgentTypes**: Map each work area to one of the VALID Agent Types in your instructions, chosen as CHOOSING AGENT TYPES below says:
   - Example: {{""typescript-modules"": ""typescript"", ""html-pages"": ""html"", ""styling"": ""css"", ""docs"": ""documentation""}}
   - Do NOT use area names (""frontend"", ""backend"") as agent types.
4. **TechnicalStack MUST NOT be empty** if the spec mentions ANY technology. Extract build tools, APIs, patterns.
5. **Constraints**: Extract EVERY restriction (""no frameworks"", ""vanilla only"", ""no server"", etc.). This is critical - downstream agents will use these to avoid spec violations.
6. **OutOfScope**: Extract features explicitly excluded. Downstream agents must NOT implement these.

## CHOOSING AGENT TYPES:

{AgentTypeGuide.Text()}

Response must be pure JSON - no code blocks or explanations.";

            var content = await ReplyToAsync(prompt, cancellationToken);

            // An empty reply throws here: read as {} it was a recommendation with no constraints (TASK-299)
            return ExtractJson(content);
        }

        /// <summary>
        /// Asks Wyrm once to repair a reply that is not valid JSON, given the parser's error (TASK-299, as Wyvern's
        /// TASK-265). Returns the extracted JSON; throws as <see cref="AnalyzeSpecificationAsync"/> does.
        /// </summary>
        public async Task<string> RepairJsonAsync(string broken, string parserError, CancellationToken cancellationToken = default)
        {
            var prompt = $@"Your reply below is not valid JSON. The parser says: {parserError}

Return the same content as valid JSON and nothing else. Change only what makes it valid, never what it says. A common
cause: a double quote inside a string must be written \"" (a quoted phrase from the specification too).

{broken}";
            return ExtractJson(await ReplyToAsync(prompt, cancellationToken));
        }

        /// <summary>
        /// Wyrm's reply to one prompt. A failed or unconfigured model call throws <see cref="ModelCallFailedException"/>
        /// with the provider's classification (TASK-319): it used to come back as "Error: …" text and fail as an unusable
        /// reply, so an outage could not be told from a model that cannot answer.
        /// </summary>
        private async Task<string> ReplyToAsync(string prompt, CancellationToken cancellationToken)
        {
            var run = await RunWithOutcomeAsync(prompt, 1, cancellationToken);
            if (run.Outcome is AgentRunOutcome.LlmFailed or AgentRunOutcome.NotConfigured)
                throw new ModelCallFailedException(
                    $"Wyrm's model call failed: {run.Detail ?? run.Outcome.ToString()}", run.Failure ?? LlmFailure.Unknown);
            return ExtractTextFromContent(run.Conversation.LastOrDefault(m => m.Role == "assistant")?.Content);
        }

        /// <summary>
        /// Runs the pre-analysis and returns a usable recommendation, or throws <see cref="InvalidOperationException"/>
        /// (TASK-299): an empty reply, JSON that still does not parse after one repair, or a recommendation with no
        /// <see cref="WyrmRecommendation.AnalysisSummary"/>. Never a default in its place: Wyrm's constraints are what
        /// Kobolds are held to.
        /// </summary>
        public async Task<WyrmRecommendation> RecommendAsync(string specificationContent, string? crossProjectContext = null,
            string? recordsSection = null, CancellationToken cancellationToken = default)
        {
            var json = await AnalyzeSpecificationAsync(specificationContent, crossProjectContext, recordsSection, cancellationToken);
            WyrmRecommendation? recommendation;
            try
            {
                recommendation = JsonSerializer.Deserialize<WyrmRecommendation>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                json = await RepairJsonAsync(json, ex.Message, cancellationToken);
                try
                {
                    recommendation = JsonSerializer.Deserialize<WyrmRecommendation>(json, JsonOptions);
                }
                catch (JsonException again)
                {
                    throw new InvalidOperationException($"Wyrm's reply is not valid JSON, even after a repair: {again.Message}");
                }
            }

            if (recommendation == null)
                throw new InvalidOperationException("Wyrm's reply holds no recommendation.");
            if (string.IsNullOrWhiteSpace(recommendation.AnalysisSummary))
                throw new InvalidOperationException("Wyrm's recommendation has no analysis summary.");
            return recommendation;
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    }
}
