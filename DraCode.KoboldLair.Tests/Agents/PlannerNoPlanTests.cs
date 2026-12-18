using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-284 (CR-6): a planner that gave no plan used to return a one-step "Execute task" plan, Ready, as if planned —
/// for a failed model call too, so a provider failure was hidden and the task ran anyway. Now a failed call throws
/// <see cref="PlanningFailedException"/> with the provider's classification, and an answer without a plan is asked once
/// more before it throws.
/// </summary>
public class PlannerNoPlanTests
{
    /// <summary>Answers each model call from a script; records how many calls were made.</summary>
    private sealed class ScriptedProvider(params Func<List<Message>, LlmResponse>[] turns) : ILlmProvider
    {
        public int Calls { get; private set; }
        public List<string> UserMessages { get; } = [];
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            UserMessages.Add(messages.Last(m => m.Role == "user").GetText());
            var turn = turns[Math.Min(Calls, turns.Length - 1)];
            Calls++;
            return Task.FromResult(turn(messages));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static LlmResponse Text(string text) =>
        new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = text }] };

    private static LlmResponse PlanCall() => new()
    {
        StopReason = "tool_use",
        Content =
        [
            new ContentBlock
            {
                Type = "tool_use", Id = "plan-1", Name = "create_implementation_plan",
                Input = new Dictionary<string, object>
                {
                    ["steps"] = System.Text.Json.JsonDocument.Parse(
                        """[{"title":"Write A.cs","description":"The file the task asks for","files_to_create":["A.cs"]}]""").RootElement.Clone()
                }
            }
        ]
    };

    private static KoboldPlannerAgent NewPlanner(ILlmProvider provider) =>
        new(provider, new AgentOptions { WorkingDirectory = Path.GetTempPath(), MaxIterations = 3 });

    [Fact]
    public async Task A_failed_model_call_throws_with_its_classification_and_is_not_a_plan()
    {
        var rateLimited = LlmFailure.FromStatusCode(429, TimeSpan.FromSeconds(30));
        var provider = new ScriptedProvider(_ => LlmResponse.Error("429 Too Many Requests", rateLimited));

        var act = () => NewPlanner(provider).CreatePlanAsync("p", "t1", "Implement A");

        var thrown = (await act.Should().ThrowAsync<PlanningFailedException>()).Which;
        thrown.Failure.Should().Be(rateLimited, "failure recovery reads the classification to retry a transient error");
        thrown.Message.Should().Contain("429 Too Many Requests");
        provider.Calls.Should().Be(1, "a failed call is not asked again for a plan");
    }

    [Fact]
    public async Task An_answer_without_a_plan_is_asked_once_more_and_then_fails()
    {
        var provider = new ScriptedProvider(_ => Text("I think the task is clear."));

        var act = () => NewPlanner(provider).CreatePlanAsync("p", "t1", "Implement A");

        var thrown = (await act.Should().ThrowAsync<PlanningFailedException>()).Which;
        thrown.Failure.Should().BeNull("the model answered; nothing failed at the provider");
        thrown.Message.Should().Contain("without a plan");
        provider.Calls.Should().Be(2, "one reminder, then the planning fails");
        provider.UserMessages[1].Should().Be(KoboldPlannerAgent.NoPlanReminder);
    }

    [Fact]
    public async Task A_plan_given_after_the_reminder_is_the_plan()
    {
        var provider = new ScriptedProvider(
            _ => Text("Sure."),
            _ => PlanCall(),
            _ => Text("planned"));

        var plan = await NewPlanner(provider).CreatePlanAsync("p", "t1", "Implement A");

        plan.Steps.Select(s => s.Title).Should().Equal(["Write A.cs"]);
        plan.Steps.Should().NotContain(s => s.Title == "Execute task");
    }

    [Fact]
    public void A_failed_planning_fails_the_kobold_with_the_failure()
    {
        var kobold = new DraCode.KoboldLair.Models.Agents.Kobold(
            new KoboldPlannerAgent(new ScriptedProvider(_ => Text("x")), new AgentOptions { WorkingDirectory = Path.GetTempPath() }),
            "coding");
        var failure = LlmFailure.FromStatusCode(503);

        kobold.FailPlanning("Planning failed: down", failure);

        kobold.Status.Should().Be(DraCode.KoboldLair.Models.Agents.KoboldStatus.Failed);
        kobold.HasError.Should().BeTrue();
        kobold.ErrorMessage.Should().Be("Planning failed: down");
        kobold.Failure.Should().Be(failure);
    }
}
