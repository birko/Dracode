using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Projects;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// Warden's <c>decision_gate</c> (TASK-023): it shows a project's knobs, marking those that follow the server default;
/// sets and clears one at a time; refuses a value a knob does not take; and only ever touches the caller's projects.
/// </summary>
public class DecisionGateToolTests
{
    private readonly Project _mine = new() { Id = "p-1", Name = "Shop" };
    private readonly Project _theirs = new() { Id = "p-2", Name = "Blog" };
    private readonly List<(string Id, DecisionGatePolicy Policy)> _stored = new();
    private readonly DecisionGatePolicy _server = new() { PersonDecidesFromPriority = GatePriority.High, DecisionTimeoutMinutes = 60 };

    private DecisionGateTool Tool() => new(
        name => new[] { _mine, _theirs }.FirstOrDefault(p => p.Name == name || p.Id == name),
        () => [(_mine.Id, _mine.Name)],
        () => _server,
        (id, policy) => { _stored.Add((id, policy)); return Task.FromResult(true); });

    private Task<string> Run(params (string Key, string Value)[] args) =>
        Tool().ExecuteAsync("", args.ToDictionary(a => a.Key, a => (object)a.Value));

    [Fact]
    public async Task Status_shows_each_knob_and_marks_those_following_the_server_default()
    {
        _mine.DecisionGate = new DecisionGatePolicy { AllowAskHuman = false };

        var status = await Run(("action", "status"), ("project", "Shop"));

        status.Should().Contain("- priority: High (server default)");
        status.Should().Contain("- ask: False").And.NotContain("- ask: False (server default)");
        status.Should().Contain("- timeout_minutes: 60 (server default)");
    }

    [Fact]
    public async Task Set_and_clear_store_one_knob_at_a_time()
    {
        _mine.DecisionGate = new DecisionGatePolicy { MaxQuestionsPerTask = 3 };

        (await Run(("action", "set"), ("project", "Shop"), ("knob", "priority"), ("value", "critical"))).Should().StartWith("Changed.");
        _stored[^1].Policy.PersonDecidesFromPriority.Should().Be(GatePriority.Critical);
        _stored[^1].Policy.MaxQuestionsPerTask.Should().Be(3, "the other knobs stay");

        (await Run(("action", "clear"), ("project", "Shop"), ("knob", "max_questions"))).Should().StartWith("Changed.");
        _stored[^1].Policy.MaxQuestionsPerTask.Should().BeNull("it follows the server default again");
        _stored[^1].Policy.PersonDecidesFromPriority.Should().Be(GatePriority.Critical);
    }

    [Fact]
    public async Task The_approval_knobs_are_set_shown_and_cleared()
    {
        (await Run(("action", "set"), ("project", "Shop"), ("knob", "plan_revision_approval"), ("value", "true"))).Should().StartWith("Changed.");
        _stored[^1].Policy.PlanRevisionApproval.Should().BeTrue();
        _mine.DecisionGate = _stored[^1].Policy;

        (await Run(("action", "status"), ("project", "Shop"))).Should().Contain("- plan_revision_approval: True")
            .And.Contain("- task_refinement_approval: False (server default)");

        (await Run(("action", "clear"), ("project", "Shop"), ("knob", "plan_revision_approval"))).Should().StartWith("Changed.");
        _stored[^1].Policy.PlanRevisionApproval.Should().BeNull();
    }

    [Theory]
    [InlineData("task_refinement_approval", "maybe")]
    [InlineData("priority", "urgent")]
    [InlineData("confidence", "150")]
    [InlineData("ask", "maybe")]
    [InlineData("max_questions", "-1")]
    [InlineData("timeout_minutes", "soon")]
    [InlineData("colour", "red")]
    public async Task A_value_a_knob_does_not_take_is_refused_and_nothing_is_stored(string knob, string value)
    {
        (await Run(("action", "set"), ("project", "Shop"), ("knob", knob), ("value", value))).Should().StartWith("Error:");
        _stored.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_users_project_reads_as_not_found()
    {
        (await Run(("action", "set"), ("project", "Blog"), ("knob", "ask"), ("value", "false"))).Should().Be("Project 'Blog' not found.");
        (await Run(("action", "status"), ("project", "Blog"))).Should().Be("Project 'Blog' not found.");
        _stored.Should().BeEmpty();
    }
}
