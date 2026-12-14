using System.Text;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Services.Checks;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Agents
{
    /// <summary>
    /// Writes a finished task's handoff note for the tasks that depend on it (TASK-274): what it built that they use, its
    /// choices, what is unfinished or fragile, what not to redo. No tools: it reads the material it is given.
    /// </summary>
    public class HandoffNoteAgent : OrchestratorAgent
    {
        public HandoffNoteAgent(ILlmProvider provider, AgentOptions? options = null) : base(provider, options)
        {
        }

        protected override List<Tool> CreateTools() => new();

        protected override string SystemPrompt => $@"You are the handoff writer 📝 of KoboldLair: a worker (Kobold) just finished a task, and later tasks that depend on it will be done by other workers who never saw this one's conversation. You write the note they read first.

{GetDepthGuidance()}

## Process
1. Read the task, its plan's step outputs and the change it made (the diff and the files it touched).
2. Find what a later task uses: routes with their request and response shapes, exported names with their signatures, data and file formats, commands and their arguments, configuration keys.
3. Find the choices the change made that a later task must follow, what it left unfinished or fragile, and what is done and must not be redone.
4. Stop: write the note in the four sections the message asks for.

## Rules, in priority order
1. Only what the material shows: every name, route, field and path must appear in the change or the step outputs. Never invent or guess one.
2. The interface section is the most important: write shapes concretely (field names and types, an example body), so a later task can use them without reading the code.
3. Short: a reader skims it. Bullets, no prose, no restating the task, no praise.
4. A section with nothing to say reads ""None."".

Reply with the four sections and nothing else.";

        /// <summary>The note's text as the model wrote it.</summary>
        public async Task<string> WriteAsync(string material, CancellationToken cancellationToken = default)
        {
            var prompt = material + $@"

## OUTPUT
Exactly these four sections, in this order, each a short bullet list:
{HandoffNote.InterfaceHeading}
{HandoffNote.ChoicesHeading}
{HandoffNote.UnfinishedHeading}
{HandoffNote.DoNotRedoHeading}";
            var messages = await RunAsync(prompt, maxIterations: 1, cancellationToken);
            return ExtractTextFromContent(messages.LastOrDefault(m => m.Role == "assistant")?.Content);
        }
    }

    /// <summary>Writes a finished task's handoff note (TASK-274); null when none could be written.</summary>
    public interface IHandoffNoteWriter
    {
        Task<string?> WriteAsync(TaskCheckInput input, IReadOnlyList<string> stepOutputs, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// <see cref="IHandoffNoteWriter"/> on a fresh <see cref="HandoffNoteAgent"/> per task, on the planner's model, its
    /// calls counted toward the task's spend.
    /// </summary>
    public sealed class HandoffNoteWriter : IHandoffNoteWriter
    {
        private readonly Func<string?, ILlmProvider> _providerFor;
        private readonly ILogger? _logger;

        /// <param name="providerFor">The planner's model for a project id (its calls tracked as <c>handoff-note</c>).</param>
        public HandoffNoteWriter(Func<string?, ILlmProvider> providerFor, ILogger? logger = null)
        {
            _providerFor = providerFor;
            _logger = logger;
        }

        public async Task<string?> WriteAsync(TaskCheckInput input, IReadOnlyList<string> stepOutputs, CancellationToken cancellationToken = default)
        {
            var provider = _providerFor(input.ProjectId);
            if (provider is Birko.AI.Resilience.Services.TrackedLlmProvider tracked)
                tracked.TaskId = input.Task.Id;
            var agent = new HandoffNoteAgent(provider, new AgentOptions { WorkingDirectory = input.WorkspacePath, Verbose = false });
            try
            {
                var material = await MaterialAsync(input, stepOutputs, cancellationToken);
                var note = HandoffNote.Parse(await agent.WriteAsync(material, cancellationToken));
                if (note == null)
                    _logger?.LogWarning("The handoff note for task {TaskId} had none of its sections; none is kept", Short(input.Task.Id));
                return note;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "The handoff note for task {TaskId} could not be written", Short(input.Task.Id));
                return null;
            }
        }

        /// <summary>What the writer reads: the task, its steps' outputs, and its change.</summary>
        public static async Task<string> MaterialAsync(TaskCheckInput input, IReadOnlyList<string> stepOutputs, CancellationToken cancellationToken = default)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## TASK").AppendLine(input.Task.FullText).AppendLine();
            if (stepOutputs.Count > 0)
            {
                sb.AppendLine("## PLAN STEP OUTPUTS");
                foreach (var output in stepOutputs)
                    sb.AppendLine($"- {output}");
                sb.AppendLine();
            }
            sb.AppendLine("## THE CHANGE");
            sb.Append(await TaskMaterial.ChangeAsync(input, cancellationToken));
            return sb.ToString();
        }

        private static string Short(string id) => id[..Math.Min(8, id.Length)];
    }

    /// <summary>A handoff note's shape (TASK-274): four sections; the interface one is what reaches tasks further down.</summary>
    public static class HandoffNote
    {
        public const string InterfaceHeading = "## Interface", ChoicesHeading = "## Choices",
            UnfinishedHeading = "## Unfinished or fragile", DoNotRedoHeading = "## Do not redo";

        /// <summary>The most a stored note keeps, and the most of its interface section a task further down hears.</summary>
        public const int MaxChars = 4_000, MaxInterfaceChars = 1_500;

        private static readonly string[] Headings = [InterfaceHeading, ChoicesHeading, UnfinishedHeading, DoNotRedoHeading];

        /// <summary>
        /// The four sections of a reply, in order, anything before the first dropped and the whole cut to
        /// <see cref="MaxChars"/>; null when the reply has none of them.
        /// </summary>
        public static string? Parse(string? reply)
        {
            if (string.IsNullOrWhiteSpace(reply))
                return null;
            var sections = Headings
                .Select(h => (Heading: h, Body: Section(reply, h)))
                .Where(s => s.Body != null)
                .Select(s => $"{s.Heading}\n{(s.Body!.Length == 0 ? "None." : s.Body)}")
                .ToList();
            if (sections.Count == 0)
                return null;
            var note = string.Join("\n\n", sections);
            return note.Length > MaxChars ? note[..MaxChars] + "\n… (cut)" : note;
        }

        /// <summary>The interface section of a note, cut to <see cref="MaxInterfaceChars"/>; null when it says nothing.</summary>
        public static string? Interface(string? note)
        {
            var body = Section(note, InterfaceHeading);
            if (string.IsNullOrWhiteSpace(body) || body.Trim().TrimEnd('.').Equals("None", StringComparison.OrdinalIgnoreCase))
                return null;
            return body.Length > MaxInterfaceChars ? body[..MaxInterfaceChars] + "\n… (cut)" : body;
        }

        /// <summary>A section's body (trimmed; empty when it has none), or null when the heading is missing.</summary>
        private static string? Section(string? text, string heading)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var start = Array.FindIndex(lines, l => l.Trim().Equals(heading, StringComparison.OrdinalIgnoreCase));
            if (start < 0)
                return null;
            var body = lines.Skip(start + 1).TakeWhile(l => !l.TrimStart().StartsWith("## ", StringComparison.Ordinal));
            return string.Join("\n", body).Trim();
        }
    }
}
