using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The per-project decision gate (TASK-023, FEATURE-029): a project's knobs override the server default, an unset knob
/// inherits it, and unset everywhere is today's behaviour. A person decides an escalation when its task is at or above
/// the priority knob, or when its latest reflection is below the confidence knob; questions follow the ask-human knobs;
/// the timeout covers parked escalations and questions.
/// </summary>
public class DecisionGateTests
{
    private static DecisionGate Gate(DecisionGatePolicy? project, DecisionGatePolicy? serverDefault = null) =>
        new(_ => DecisionGatePolicy.Effective(project, serverDefault));

    private static TaskRecord Task(TaskPriority priority) => new() { Id = "t-1", ProjectId = "p-1", Priority = priority };

    private static EscalationAlert Alert(int? confidence = null) => new()
    {
        ProjectId = "p-1",
        TaskId = "t-1",
        Type = EscalationType.WrongApproach,
        Summary = "stuck",
        ReflectionHistory = confidence is { } c ? [new ReflectionEntry { ConfidencePercent = c }] : [],
    };

    [Fact]
    public void Unset_everywhere_is_todays_behaviour()
    {
        var gate = Gate(null);

        gate.Choose(Alert(confidence: 5), Task(TaskPriority.Critical)).Disposition.Should().Be(EscalationDisposition.AutoResolve);
        gate.Choose(Alert(), Task(TaskPriority.Critical)).Timeout.Should().BeNull();
        gate.For("p-1").Should().Be(new AskHumanLimits(Allow: true, MaxQuestionsPerTask: null, Timeout: null));
    }

    [Theory]
    [InlineData(GatePriority.Critical, TaskPriority.Critical, true)]
    [InlineData(GatePriority.Critical, TaskPriority.High, false)]
    [InlineData(GatePriority.High, TaskPriority.Critical, true)]
    [InlineData(GatePriority.High, TaskPriority.High, true)]
    [InlineData(GatePriority.High, TaskPriority.Normal, false)]
    [InlineData(GatePriority.Low, TaskPriority.Low, true)]
    [InlineData(GatePriority.Off, TaskPriority.Critical, false)]
    public void A_person_decides_escalations_on_tasks_at_or_above_the_priority_knob(GatePriority knob, TaskPriority task, bool person)
    {
        var route = Gate(new DecisionGatePolicy { PersonDecidesFromPriority = knob }).Choose(Alert(), Task(task));

        route.Disposition.Should().Be(person ? EscalationDisposition.HumanDecisionRequired : EscalationDisposition.AutoResolve);
    }

    [Theory]
    [InlineData(40, 39, true)]
    [InlineData(40, 40, false)]
    [InlineData(40, 90, false)]
    [InlineData(0, 1, false)]
    public void A_person_decides_an_escalation_whose_latest_reflection_is_below_the_confidence_knob(int knob, int confidence, bool person)
    {
        var alert = Alert(confidence);
        alert.ReflectionHistory.Insert(0, new ReflectionEntry { ConfidencePercent = 1 }); // an older reflection does not count

        var route = Gate(new DecisionGatePolicy { PersonDecidesBelowConfidence = knob }).Choose(alert, Task(TaskPriority.Low));

        route.Disposition.Should().Be(person ? EscalationDisposition.HumanDecisionRequired : EscalationDisposition.AutoResolve);
    }

    [Fact]
    public void An_escalation_with_no_reflection_is_not_caught_by_the_confidence_knob()
    {
        Gate(new DecisionGatePolicy { PersonDecidesBelowConfidence = 50 }).Choose(Alert(), Task(TaskPriority.Low))
            .Disposition.Should().Be(EscalationDisposition.AutoResolve);
    }

    [Fact]
    public void A_parked_escalation_and_a_question_wait_for_the_timeout_and_zero_means_no_timeout()
    {
        var gate = Gate(new DecisionGatePolicy { PersonDecidesFromPriority = GatePriority.Low, DecisionTimeoutMinutes = 30 });

        gate.Choose(Alert(), Task(TaskPriority.Normal)).Timeout.Should().Be(TimeSpan.FromMinutes(30));
        gate.For("p-1").Timeout.Should().Be(TimeSpan.FromMinutes(30));
        Gate(new DecisionGatePolicy { PersonDecidesFromPriority = GatePriority.Low, DecisionTimeoutMinutes = 0 })
            .Choose(Alert(), Task(TaskPriority.Normal)).Timeout.Should().BeNull();
    }

    [Fact]
    public void The_ask_human_knobs_limit_questions_and_a_zero_cap_means_no_cap()
    {
        Gate(new DecisionGatePolicy { AllowAskHuman = false }).For("p-1").Allow.Should().BeFalse();
        Gate(new DecisionGatePolicy { MaxQuestionsPerTask = 3 }).For("p-1").MaxQuestionsPerTask.Should().Be(3);
        Gate(new DecisionGatePolicy { MaxQuestionsPerTask = 0 }).For("p-1").MaxQuestionsPerTask.Should().BeNull();
    }

    [Fact]
    public void A_project_knob_overrides_the_server_default_and_an_unset_one_inherits_it()
    {
        var serverDefault = new DecisionGatePolicy
        {
            PersonDecidesFromPriority = GatePriority.High, AllowAskHuman = false, DecisionTimeoutMinutes = 60, MaxQuestionsPerTask = 2,
        };
        var project = new DecisionGatePolicy { PersonDecidesFromPriority = GatePriority.Off, AllowAskHuman = true };

        var effective = DecisionGatePolicy.Effective(project, serverDefault);

        effective.PersonDecidesFromPriority.Should().Be(GatePriority.Off, "the project turned the server's knob off");
        effective.AllowAskHuman.Should().BeTrue();
        effective.DecisionTimeoutMinutes.Should().Be(60, "unset on the project, so the server's");
        effective.MaxQuestionsPerTask.Should().Be(2);
        effective.PersonDecidesBelowConfidence.Should().BeNull("unset on both");
    }

    [Fact]
    public async Task A_projects_policy_is_stored_and_read_back_after_a_restart_and_an_empty_one_is_stored_as_none()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dracode_gate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "koboldlair.db");
        try
        {
            var first = new DraCode.KoboldLair.Data.Repositories.Sql.SqlProjectRepository(db);
            await first.InitializeAsync();
            var project = new Project { Name = "gate", OwnerId = "u-1" };
            await first.AddAsync(project);
            project.DecisionGate = new DecisionGatePolicy { PersonDecidesFromPriority = GatePriority.Off, DecisionTimeoutMinutes = 15 };
            await first.UpdateAsync(project);

            // A fresh repository on the same database, as after a restart (the first one caches its projects)
            var second = new DraCode.KoboldLair.Data.Repositories.Sql.SqlProjectRepository(db);
            await second.InitializeAsync();
            var read = second.GetById(project.Id)!.DecisionGate;
            read.Should().NotBeNull();
            read!.PersonDecidesFromPriority.Should().Be(GatePriority.Off, "Off is stored, not mistaken for unset");
            read.DecisionTimeoutMinutes.Should().Be(15);
            read.AllowAskHuman.Should().BeNull();

            project.DecisionGate = new DecisionGatePolicy();
            await first.UpdateAsync(project);
            var third = new DraCode.KoboldLair.Data.Repositories.Sql.SqlProjectRepository(db);
            await third.InitializeAsync();
            third.GetById(project.Id)!.DecisionGate.Should().BeNull("a policy with no knob set is stored as none");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void A_policy_that_cannot_be_read_keeps_todays_behaviour()
    {
        var gate = new DecisionGate(_ => throw new InvalidOperationException("no project"));

        gate.Choose(Alert(), Task(TaskPriority.Critical)).Disposition.Should().Be(EscalationDisposition.AutoResolve);
        gate.For("p-1").Should().Be(new AskHumanLimits());
    }
}
