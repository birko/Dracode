using System.Text.Json;
using Birko.AI.Agents;

namespace DraCode.KoboldLair.Models.Agents;

/// <summary>
/// What Wyvern proposes for a task that escalated TaskInfeasible, NeedsSplit or MissingDependency (TASK-257): Drake
/// applies it. An answer that cannot be applied as it stands is <see cref="RefinementAction.NoChange"/> with
/// <see cref="Problem"/> saying why.
/// </summary>
public class WyvernRefinementResult
{
    public RefinementAction Action { get; set; } = RefinementAction.NoChange;

    /// <summary>Wyvern's reason, told to the task.</summary>
    public string Reason { get; set; } = "";

    /// <summary>A split: what the original task still does once its parts are done.</summary>
    public string? Remaining { get; set; }

    /// <summary>A split: the new parts, in the order they run (two to five).</summary>
    public List<RefinedTask> Subtasks { get; set; } = new();

    /// <summary>A missing dependency covered by an existing task: its tag.</summary>
    public string? DependsOn { get; set; }

    /// <summary>A missing dependency no task covers: the task to create.</summary>
    public RefinedTask? NewDependency { get; set; }

    /// <summary>A revision: the task's new text, without its tag or dependency clause.</summary>
    public string? Revised { get; set; }

    /// <summary>Why the answer was not usable; null when it was.</summary>
    public string? Problem { get; set; }

    public const int MaxSubtasks = 5;

    public static WyvernRefinementResult Unusable(string problem) => new() { Problem = problem };

    /// <summary>Reads Wyvern's JSON answer (fenced or bare).</summary>
    public static WyvernRefinementResult Parse(string? reply)
    {
        string? json;
        try
        {
            json = string.IsNullOrWhiteSpace(reply) ? null : OrchestratorAgent.ExtractJson(reply);
        }
        catch (InvalidOperationException ex)
        {
            return Unusable($"the answer held no JSON ({ex.Message})");
        }
        if (string.IsNullOrWhiteSpace(json))
            return Unusable("the answer held no JSON");

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Unusable($"the answer's JSON did not parse ({ex.Message})");
        }
        if (root.ValueKind != JsonValueKind.Object)
            return Unusable("the answer was not a JSON object");

        var reason = Text(root, "reason");
        if (reason == null)
            return Unusable("the answer gave no reason");

        var result = new WyvernRefinementResult { Reason = reason };
        switch (Text(root, "action")?.ToLowerInvariant())
        {
            case "split":
                result.Remaining = Text(root, "remaining");
                result.Subtasks = Tasks(root, "subtasks");
                if (result.Remaining == null)
                    return Unusable("a split must say what the original task still does (remaining)");
                if (result.Subtasks.Count is < 2 or > MaxSubtasks)
                    return Unusable($"a split must have 2 to {MaxSubtasks} sub-tasks, each with a title and a description");
                result.Action = RefinementAction.Split;
                return result;
            case "add_dependency":
                result.DependsOn = Text(root, "dependsOn")?.Trim('[', ']', ' ');
                result.NewDependency = root.TryGetProperty("newDependency", out var nd) ? TaskOf(nd) : null;
                if ((result.DependsOn == null) == (result.NewDependency == null))
                    return Unusable("a missing dependency must name either an existing task (dependsOn) or a new one (newDependency)");
                result.Action = RefinementAction.AddDependency;
                return result;
            case "revise":
                result.Revised = Text(root, "revised");
                if (result.Revised == null)
                    return Unusable("a revision must give the task's new text (revised)");
                result.Action = RefinementAction.ReviseComplexity;
                return result;
            case "remove":
                result.Action = RefinementAction.Remove;
                return result;
            case "no_change":
                return result;
            case var other:
                return Unusable($"unknown action '{other}'");
        }
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : null;

    private static RefinedTask? TaskOf(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && Text(e, "title") is { } title && Text(e, "description") is { } description
            ? new RefinedTask(title, description)
            : null;

    private static List<RefinedTask> Tasks(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
            return new();
        var tasks = list.EnumerateArray().Select(TaskOf).ToList();
        return tasks.Any(t => t == null) ? new() : tasks.Select(t => t!).ToList();
    }
}

/// <summary>A task Wyvern proposes: its title and its description, in the task description format.</summary>
public sealed record RefinedTask(string Title, string Description);

// Never stored; Remove appended (TASK-257)
public enum RefinementAction { Split, AddDependency, ReviseComplexity, RevisePriority, NoChange, Remove }
