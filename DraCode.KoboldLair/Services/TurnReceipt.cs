using System.Collections.Concurrent;
using Birko.AI.Agents;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// The tools Dragon and its council ran during one of Dragon's replies (TASK-234), recorded by <see cref="Hooks"/>
    /// set on each agent. <see cref="Start"/> begins a new turn.
    /// </summary>
    public sealed class TurnLedger
    {
        /// <summary>One tool call: who ran it, its input, its full result, and whether it failed.</summary>
        public sealed record Entry(string Agent, string Tool, IReadOnlyDictionary<string, object> Input, string Result, bool IsError);

        private ConcurrentQueue<Entry> _entries = new();

        /// <summary>Forgets the previous turn's calls.</summary>
        public void Start() => _entries = new ConcurrentQueue<Entry>();

        public void Add(Entry entry) => _entries.Enqueue(entry);

        public IReadOnlyList<Entry> Entries => _entries.ToArray();

        /// <summary>Hooks that record <paramref name="agent"/>'s tool calls in this ledger.</summary>
        public IAgentHooks Hooks(string agent) => new Recorder(this, agent);

        private sealed class Recorder(TurnLedger ledger, string agent) : AgentHooks
        {
            public override ValueTask OnToolCallFinishedAsync(ToolCallFinished call, CancellationToken cancellationToken)
            {
                ledger.Add(new Entry(agent, call.ToolName, call.Input, call.Result ?? call.Exception?.Message ?? "",
                    call.IsError || call.Exception != null));
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    /// What a reply of Dragon's did, written by code from the tools that ran (TASK-234), never by the model: the changes
    /// made (who made them and on what), the ones that failed, and the output of the read tools the reply rests on.
    /// </summary>
    public sealed record TurnReceipt(IReadOnlyList<string> Changes, IReadOnlyList<string> Failed, IReadOnlyList<TurnReceipt.Source> Sources)
    {
        /// <summary>A read tool's output, as it returned it (cut at <see cref="MaxSourceChars"/>).</summary>
        public sealed record Source(string Agent, string Tool, string Output, bool Truncated);

        /// <summary>How much of one read tool's output is carried.</summary>
        public const int MaxSourceChars = 12_000;

        /// <summary>One line for the person: what was changed and what failed, or that nothing was changed.</summary>
        public string Summary =>
            Changes.Count == 0 && Failed.Count == 0 ? "Nothing was changed."
            : string.Join(" ", new[]
            {
                Changes.Count > 0 ? $"Changed: {string.Join("; ", Changes)}." : null,
                Failed.Count > 0 ? $"Failed: {string.Join("; ", Failed)}." : null
            }.Where(p => p != null));

        private enum Kind { Change, Read, Neither }

        /// <summary>Tools that only read, whatever their input.</summary>
        private static readonly HashSet<string> ReadTools = new(StringComparer.Ordinal)
        {
            "view_specification_history", "project_progress", "view_task_details", "view_cost_report", "view_workspace",
            "view_analysis", "view_verification_report", "agent_status", "git_diff", "list_projects", "project_decisions"
        };

        /// <summary>Tools whose read actions are listed; any other action of theirs changes something.</summary>
        private static readonly Dictionary<string, HashSet<string>> ReadActions = new(StringComparer.Ordinal)
        {
            ["manage_specification"] = ["list", "load"],
            ["manage_feature"] = ["list"],
            ["process_features"] = ["list"],
            ["add_existing_project"] = ["scan"],
            ["manage_agents"] = ["status", "get"],
            ["git_status"] = ["branches", "status", "check_merge"],
            ["lifecycle_layer"] = ["status"],
            ["decision_gate"] = ["status"],
            ["preview"] = ["status"],
            ["batch_task_operations"] = ["list_blocked"],
            ["view_notifications"] = ["list", "project"],
            ["pending_decisions"] = ["list"],
            ["retry_analysis"] = ["list", "status"],
            ["retry_failed_task"] = ["list"],
            ["retry_verification"] = ["list", "status"],
            ["manage_external_paths"] = ["list"],
            ["user_settings"] = ["view"]
        };

        /// <summary>Tools that only change something.</summary>
        private static readonly HashSet<string> ChangeTools = new(StringComparer.Ordinal)
        {
            "delete_feature", "approve_specification", "git_commit", "git_merge", "cancel_project", "delete_project",
            "pause_project", "resume_project", "suspend_project", "reset_project", "cancel_task", "skip_verification",
            "set_task_priority"
        };

        /// <summary>Tools that neither change anything nor carry a report: Dragon's own reading and its delegation.</summary>
        private static readonly HashSet<string> OtherTools = new(StringComparer.Ordinal)
        {
            "delegate_to_council", "read_file", "list_files"
        };

        /// <summary>Whether <paramref name="tool"/> is classified; one that is not counts as a change.</summary>
        public static bool Knows(string tool) =>
            ReadTools.Contains(tool) || ReadActions.ContainsKey(tool) || ChangeTools.Contains(tool) || OtherTools.Contains(tool);

        /// <summary>
        /// Whether <paramref name="tool"/> changes something with <paramref name="action"/>: what the receipt reports and
        /// what a caller needs a permission for (TASK-361).
        /// </summary>
        public static bool IsChange(string tool, string? action) => KindOf(tool, action) == Kind.Change;

        /// <summary>The tools read an action in any case, so it is matched so here.</summary>
        private static Kind KindOf(string tool, string? action) =>
            OtherTools.Contains(tool) ? Kind.Neither
            : ReadTools.Contains(tool) ? Kind.Read
            : ReadActions.TryGetValue(tool, out var reads) ? (action != null && reads.Contains(action.ToLowerInvariant()) ? Kind.Read : Kind.Change)
            : Kind.Change; // a tool nobody classified is reported as a change, never hidden

        private static readonly string[] TargetKeys =
            ["name", "specification_name", "project", "project_name", "project_id", "feature_name", "branch", "task_id", "decision_id"];

        public static TurnReceipt Build(IReadOnlyList<TurnLedger.Entry> entries)
        {
            var changes = new List<string>();
            var failed = new List<string>();
            var sources = new List<Source>();
            foreach (var e in entries)
            {
                var action = Value(e.Input, "action");
                var kind = KindOf(e.Tool, action);
                if (kind == Kind.Neither)
                    continue;
                if (kind == Kind.Read)
                {
                    if (DidFail(e))
                        continue;
                    var cut = e.Result.Length > MaxSourceChars;
                    sources.Add(new Source(e.Agent, action != null && ReadActions.ContainsKey(e.Tool) ? $"{e.Tool} {action}" : e.Tool,
                        cut ? e.Result[..MaxSourceChars] : e.Result, cut));
                    continue;
                }
                var targets = TargetKeys.Select(k => Value(e.Input, k)).Where(v => !string.IsNullOrEmpty(v)).Distinct().Take(3).ToList();
                var line = $"{e.Agent}: {e.Tool}{(action != null ? " " + action : "")}{(targets.Count > 0 ? $" ({string.Join(", ", targets)})" : "")}";
                (DidFail(e) ? failed : changes).Add(line);
            }
            return new TurnReceipt(changes, failed, sources);
        }

        /// <summary>A failed call: an error, or a reply that opens with or reports a refusal.</summary>
        private static bool DidFail(TurnLedger.Entry e)
        {
            if (e.IsError)
                return true;
            var text = e.Result.TrimStart();
            return text.StartsWith("Error", StringComparison.OrdinalIgnoreCase) || text.StartsWith("❌", StringComparison.Ordinal)
                   || text.Contains("**Merge failed**", StringComparison.Ordinal) || text.Contains("**Merge aborted**", StringComparison.Ordinal);
        }

        private static string? Value(IReadOnlyDictionary<string, object> input, string key) =>
            input.TryGetValue(key, out var v) && v?.ToString() is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
    }
}
