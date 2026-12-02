using System.Text.Json;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A Kobold's conversation checkpoint through Birko's (TASK-133, Birko TASK-535): a resumed Kobold gets back its text,
/// tool calls and tool results as it wrote them; the trim to 50 never splits a tool call from its result and keeps the
/// first user message; a file saved by the code before this one is still resumed.
/// </summary>
public class KoboldCheckpointTests : IDisposable
{
    private const string ProjectId = "proj-checkpoint";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-checkpoint-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private KoboldPlanService Plans()
    {
        Directory.CreateDirectory(_dir);
        var projects = new ProjectRepository(_dir);
        if (projects.GetById(ProjectId) == null)
            projects.Add(new Project { Id = ProjectId, Name = "checkpoint", OwnerId = "o", Paths = { Output = _dir } });
        return new KoboldPlanService(_dir, projectRepository: projects, debounceIntervalMs: 0);
    }

    private static async Task<KoboldImplementationPlan> SavedPlan(KoboldPlanService plans, int stepIndex = 1, List<int>? batch = null)
    {
        var plan = new KoboldImplementationPlan
        {
            ProjectId = ProjectId, TaskId = Guid.NewGuid().ToString(), TaskDescription = "work",
            Steps = [new ImplementationStep { Index = 1, Title = "one" }, new ImplementationStep { Index = 2, Title = "two" }],
            CurrentStepIndex = stepIndex, BatchSteps = batch,
        };
        await plans.SavePlanAsync(plan);
        return plan;
    }

    private static Message User(string text) => new() { Role = "user", Content = text };

    private static Message Call(string id, string text) => new()
    {
        Role = "assistant",
        Content = new List<ContentBlock>
        {
            new() { Type = "text", Text = text },
            new() { Type = "tool_use", Id = id, Name = "write_file", Input = new Dictionary<string, object> { ["path"] = $"{id}.txt" } },
        },
    };

    private static Message Result(string id) => new()
    {
        Role = "user",
        Content = new List<object> { new { type = "tool_result", tool_use_id = id, content = $"wrote {id}.txt" } },
    };

    /// <summary>The tool_use ids before each tool_result, so a result whose call was trimmed away is found.</summary>
    private static void EveryResultFollowsItsCall(List<Message> conversation)
    {
        var calls = new HashSet<string>();
        foreach (var message in conversation)
        {
            var json = JsonSerializer.SerializeToElement(message.Content, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            if (json.ValueKind != JsonValueKind.Array) continue;
            foreach (var block in json.EnumerateArray())
            {
                var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "tool_use") calls.Add(block.GetProperty("id").GetString()!);
                if (type == "tool_result") calls.Should().Contain(block.GetProperty("tool_use_id").GetString()!, "a result never loses its call");
            }
        }
    }

    [Fact]
    public async Task A_restored_conversation_reads_back_its_text_tool_calls_and_results()
    {
        var plans = Plans();
        var plan = await SavedPlan(plans, stepIndex: 1, batch: [0, 1]);
        await plans.SaveConversationCheckpointAsync(plan, [User("Build the game"), Call("t1", "Writing the page"), Result("t1")]);

        var checkpoint = await plans.LoadConversationCheckpointAsync(ProjectId, plan.TaskId);
        var restored = KoboldPlanService.RestoreConversation(checkpoint!);

        checkpoint!.StepIndex.Should().Be(1);
        checkpoint.BatchSteps.Should().Equal(0, 1);
        checkpoint.MessageCount.Should().Be(3);
        restored.Select(m => m.Role).Should().Equal("user", "assistant", "user");
        restored[0].GetText().Should().Be("Build the game", "restored text used to read back empty");
        restored[1].GetText().Should().Contain("Writing the page");
        var call = restored[1].Content.Should().BeAssignableTo<List<ContentBlock>>().Subject;
        call.Should().Contain(b => b.Type == "tool_use" && b.Id == "t1" && b.Name == "write_file");
        EveryResultFollowsItsCall(restored);
    }

    [Theory]
    [InlineData(55)]
    [InlineData(56)]
    [InlineData(57)]
    public async Task Trimming_to_50_keeps_the_first_user_message_and_never_splits_a_call_from_its_result(int turns)
    {
        var plans = Plans();
        var plan = await SavedPlan(plans);
        var conversation = new List<Message> { User("The task: build the game") };
        for (var i = 0; conversation.Count < turns; i++)
        {
            conversation.Add(Call($"t{i}", $"step {i}"));
            conversation.Add(Result($"t{i}"));
        }

        await plans.SaveConversationCheckpointAsync(plan, conversation);
        var restored = KoboldPlanService.RestoreConversation((await plans.LoadConversationCheckpointAsync(ProjectId, plan.TaskId))!);

        restored.Count.Should().BeLessThanOrEqualTo(50);
        restored[0].GetText().Should().Be("The task: build the game");
        EveryResultFollowsItsCall(restored);
    }

    [Fact]
    public async Task A_checkpoint_saved_by_the_older_code_is_still_resumed_with_its_text()
    {
        var plans = Plans();
        var plan = await SavedPlan(plans, stepIndex: 1);
        await plans.SaveConversationCheckpointAsync(plan, [User("placeholder")]); // makes the file, which is then replaced
        var file = Directory.EnumerateFiles(Path.Combine(_dir, "kobold-plans"), "*-context.json", SearchOption.AllDirectories)
            .Should().ContainSingle().Subject;

        // What the code before TASK-133 wrote: each message's content serialized as it was, trimmed by count alone
        var old = new List<Message> { Result("t0"), Call("t1", "Writing the page"), Result("t1"), User("Carry on") };
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            taskId = plan.TaskId, projectId = ProjectId, stepIndex = 1, batchSteps = (List<int>?)null, savedAt = DateTime.UtcNow,
            messages = old.Select(m => new { role = m.Role, content = JsonSerializer.SerializeToElement(m.Content, options) }),
        }, options));

        var checkpoint = await plans.LoadConversationCheckpointAsync(ProjectId, plan.TaskId);
        var restored = KoboldPlanService.RestoreConversation(checkpoint!);

        checkpoint!.StepIndex.Should().Be(1);
        restored.Should().NotBeEmpty();
        restored.Should().Contain(m => m.GetText().Contains("Writing the page"));
        restored.Last().GetText().Should().Be("Carry on");
        restored.Should().Contain(m => JsonSerializer.Serialize(m.Content, (JsonSerializerOptions?)null).Contains("wrote t1.txt"),
            "a result whose call survived is kept");
        restored.Should().NotContain(m => JsonSerializer.Serialize(m.Content, (JsonSerializerOptions?)null).Contains("wrote t0.txt"),
            "a result whose call was trimmed away is dropped");
        restored[0].Role.Should().Be("user", "a conversation opens with a user turn");
        EveryResultFollowsItsCall(restored);
    }
}
