using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Orchestration.Services;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-303. CR-34: a parallel batch's copy of the plan was merged into the stored plan for its steps, log, assignments
/// and a failure, never its reflections or escalations, so a batch's escalation was never on the plan. CR-35: each batch's
/// copy is loaded before its siblings finish, so no copy saw every step done, the plan was never marked Completed, and
/// the parallel run left its task Working with no Kobold, for orphan recovery to rerun it as an unfinished run.
/// </summary>
public class ParallelBatchMergeTests : IAsyncLifetime
{
    private const string ProjectId = "proj-batches";
    private string _dir = null!;
    private ProjectRepository _projects = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_batches_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _projects = new ProjectRepository(_dir);
        _projects.Add(new Project { Id = ProjectId, Name = "batches", OwnerId = "o", Paths = { Output = _dir } });
        await Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private KoboldPlanService Plans() => new(_dir, projectRepository: _projects, debounceIntervalMs: 0);

    // Steps 1 and 2 touch different files, so they run as one group of two batches
    private static KoboldImplementationPlan Plan(string taskId) => new()
    {
        ProjectId = ProjectId, TaskId = taskId, TaskDescription = "Build the storage layer",
        Steps =
        [
            new ImplementationStep { Index = 1, Title = "one", FilesToCreate = ["a.txt"] },
            new ImplementationStep { Index = 2, Title = "two", FilesToCreate = ["b.txt"] },
        ]
    };

    /// <summary>What a batch Kobold does to its own copy: finishes its steps, reflects and escalates once.</summary>
    private static void Work(KoboldImplementationPlan copy, int stepIndex, string who)
    {
        copy.BatchSteps = [stepIndex];
        copy.Steps[stepIndex].Status = StepStatus.Completed;
        copy.Reflections.Add(new ReflectionEntry
        {
            StepIndex = stepIndex, Iteration = 3, ProgressPercent = 100, ConfidencePercent = 80,
            Timestamp = DateTime.UtcNow.AddSeconds(stepIndex)
        });
        copy.Escalations.Add(new EscalationAlert { ProjectId = ProjectId, TaskId = copy.TaskId, Summary = $"{who} was unsure" });
    }

    [Fact]
    public async Task Two_batches_saved_one_after_the_other_keep_both_reflections_and_escalations_and_complete_the_plan()
    {
        var plans = Plans();
        await plans.SavePlanAsync(Plan("t1"));
        // Both copies are loaded before either batch saves, as parallel batches start together
        var first = (await plans.LoadPlanAsync(ProjectId, "t1"))!;
        var second = (await plans.LoadPlanAsync(ProjectId, "t1"))!;

        Work(first, 0, "first");
        await plans.SavePlanAsync(first);
        (await plans.LoadPlanAsync(ProjectId, "t1"))!.Status.Should().NotBe(PlanStatus.Completed, "step 2 is still open");

        Work(second, 1, "second");
        await plans.SavePlanAsync(second);

        var stored = (await Plans().LoadPlanAsync(ProjectId, "t1"))!;
        stored.Steps.Should().OnlyContain(s => s.Status == StepStatus.Completed);
        stored.Reflections.Select(r => r.StepIndex).Should().BeEquivalentTo([0, 1]);
        stored.Escalations.Select(e => e.Summary).Should().BeEquivalentTo(["first was unsure", "second was unsure"]);
        stored.Status.Should().Be(PlanStatus.Completed, "every step succeeded, though no single copy saw it");
    }

    [Fact]
    public async Task A_batch_saved_twice_adds_its_reflection_and_escalation_once()
    {
        var plans = Plans();
        await plans.SavePlanAsync(Plan("t2"));
        var copy = (await plans.LoadPlanAsync(ProjectId, "t2"))!;
        Work(copy, 0, "first");

        await plans.SavePlanAsync(copy);
        await plans.SavePlanAsync(copy);

        var stored = (await Plans().LoadPlanAsync(ProjectId, "t2"))!;
        stored.Reflections.Should().ContainSingle();
        stored.Escalations.Should().ContainSingle();
    }

    private sealed class NoProvider : ILlmProvider
    {
        public string Name => "none";
        public Action<string, string>? MessageCallback { get; set; }
        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>TASK-402: a later group may modify what the unfinished step was to create.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_group_with_a_step_left_open_ends_the_run_before_the_next_group(bool ranOut)
    {
        var projects = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await projects.InitializeAsync();
        var kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration { ProjectsPath = _dir });
        var plans = Plans();
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the storage layer");
        tracker.UpdateTask(task, TaskStatus.Working, "coding");
        var drake = new Drake(kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId, planService: plans,
            planningConfig: new PlanningConfiguration { ExecutionMode = "parallel", MaxParallelSteps = 2 });
        // Steps 1 and 2 are one group; step 3 modifies what step 2 creates
        var plan = Plan(task.Id);
        plan.Steps =
        [
            new ImplementationStep { Index = 1, Title = "one", FilesToCreate = ["a.txt"] },
            new ImplementationStep { Index = 2, Title = "two", FilesToCreate = ["b.txt"] },
            new ImplementationStep { Index = 3, Title = "three", FilesToModify = ["b.txt"] }
        ];
        await plans.SavePlanAsync(plan);
        var ran = new System.Collections.Concurrent.ConcurrentBag<int>();
        drake.StepBatchRunner = async (t, batch, _) =>
        {
            var index = batch.Single().Index;
            ran.Add(index);
            if (index != 2 || !ranOut)
            {
                var copy = (await plans.LoadPlanAsync(ProjectId, t.Id))!;
                Work(copy, index - 1, $"batch {index}");
                await plans.SavePlanAsync(copy);
            }
            return (new List<Message>(), new Kobold(new CodingAgent(new NoProvider(), new AgentOptions()), "coding"));
        };

        await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null,
            CancellationToken.None);

        ran.Should().BeEquivalentTo(ranOut ? new[] { 1, 2 } : [1, 2, 3]);
        task.Status.Should().Be(ranOut ? TaskStatus.Working : TaskStatus.Done, "an unfinished task is taken up again from its plan");
    }

    [Fact]
    public async Task A_parallel_run_whose_batches_finish_every_step_leaves_its_task_done()
    {
        var db = Path.Combine(_dir, "koboldlair.db");
        var projects = new SqlProjectRepository(db);
        await projects.InitializeAsync();
        var kobolds = new KoboldFactory(projects, NullLoggerFactory.Instance, new KoboldLairConfiguration { ProjectsPath = _dir });
        var plans = Plans();
        var tracker = new TaskTracker();
        var task = tracker.AddTask("[api-1] Build the storage layer");
        tracker.UpdateTask(task, TaskStatus.Working, "coding");
        var drake = new Drake(kobolds, tracker, Path.Combine(_dir, "backend-tasks.md"), "ollama",
            projectId: ProjectId, planService: plans,
            planningConfig: new PlanningConfiguration { ExecutionMode = "parallel", MaxParallelSteps = 2 });

        var plan = Plan(task.Id);
        await plans.SavePlanAsync(plan);
        drake.StepBatchRunner = async (t, batch, _) =>
        {
            var copy = (await plans.LoadPlanAsync(ProjectId, t.Id))!;
            var index = batch.Single().Index - 1;
            Work(copy, index, $"batch {index + 1}");
            await plans.SavePlanAsync(copy);
            return (new List<Message>(), new Kobold(new CodingAgent(new NoProvider(), new AgentOptions()), "coding"));
        };

        await drake.ExecuteTaskParallelAsync(task, plan, new StepDependencyAnalyzer(), "coding", 10, null, null,
            CancellationToken.None);

        task.Status.Should().Be(TaskStatus.Done, "the parallel run finishes a task whose batches finished every step");
        (await plans.LoadPlanAsync(ProjectId, task.Id))!.Escalations.Should().HaveCount(2);
    }
}
