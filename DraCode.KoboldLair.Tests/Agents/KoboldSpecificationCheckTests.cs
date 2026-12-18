using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-297 (CR-28): a Kobold's specification check. Its recorded hash was never set, so on the run without a plan the
/// check always read the specification as changed and replaced the whole context Drake built with the bare file, dropping
/// the "⛔ PROJECT CONSTRAINTS" block, the analysis, the structure and the dependency context; the plan runs never
/// checked at all. Now the Kobold records the specification's own text when assigned, every run path checks before its
/// first model call, and a change replaces only that text. Drake's plan-filtered file list (on by default) rebuilt the
/// context from the bare file too; it now swaps only the structure section.
/// </summary>
public class KoboldSpecificationCheckTests : IAsyncLifetime
{
    private const string Constraints = "## ⛔ PROJECT CONSTRAINTS (MUST NOT VIOLATE)\n- No CSS frameworks\n";
    private const string Original = "# Menu\n\nA menu page.";
    private const string Changed = "# Menu\n\nA menu page with prices.";
    private const string Dependencies = "\n## Dependencies\n- [ui-1] is done\n";

    private string _dir = null!;
    private string _spec = null!;

    public Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_speccheck_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _spec = Path.Combine(_dir, "specification.md");
        File.WriteAllText(_spec, Original);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private sealed class CapturingProvider : ILlmProvider
    {
        public string? FirstPrompt;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            FirstPrompt ??= messages.First(m => m.Role == "user").Content?.ToString();
            return Task.FromResult(new LlmResponse
            {
                StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "done" }]
            });
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    public enum RunPath { NoPlan, BasicPlan, EnhancedPlan }

    private async Task<string> FirstPromptOf(RunPath path)
    {
        var model = new CapturingProvider();
        var agent = new CodingAgent(model, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "build the menu page", "p", Constraints + Original + Dependencies,
            specificationVersion: 1, specificationPath: _spec, specificationText: Original);
        if (path != RunPath.NoPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                Steps = [new ImplementationStep { Index = 1, Title = "write the page" }]
            };

        switch (path)
        {
            case RunPath.NoPlan: await kobold.StartWorkingAsync(maxIterations: 2); break;
            case RunPath.BasicPlan: await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2); break;
            default: await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 2); break;
        }

        return model.FirstPrompt!;
    }

    [Theory]
    [InlineData(RunPath.NoPlan)]
    [InlineData(RunPath.BasicPlan)]
    [InlineData(RunPath.EnhancedPlan)]
    public async Task An_unchanged_specification_keeps_the_context_drake_gave(RunPath path)
    {
        var prompt = await FirstPromptOf(path);

        prompt.Should().Contain(Constraints + Original + Dependencies);
    }

    [Theory]
    [InlineData(RunPath.NoPlan)]
    [InlineData(RunPath.BasicPlan)]
    [InlineData(RunPath.EnhancedPlan)]
    public async Task A_changed_specification_is_reloaded_with_the_constraints_and_the_rest_kept(RunPath path)
    {
        var model = new CapturingProvider();
        var agent = new CodingAgent(model, new AgentOptions { WorkingDirectory = _dir, Verbose = false });
        var kobold = new Kobold(agent, "coding");
        kobold.AssignTask(Guid.NewGuid(), "build the menu page", "p", Constraints + Original + Dependencies,
            specificationVersion: 1, specificationPath: _spec, specificationText: Original);
        if (path != RunPath.NoPlan)
            kobold.ImplementationPlan = new KoboldImplementationPlan
            {
                Steps = [new ImplementationStep { Index = 1, Title = "write the page" }]
            };
        File.WriteAllText(_spec, Changed); // changed while the task waited

        switch (path)
        {
            case RunPath.NoPlan: await kobold.StartWorkingAsync(maxIterations: 2); break;
            case RunPath.BasicPlan: await kobold.StartWorkingWithPlanAsync(planService: null, maxIterations: 2); break;
            default: await kobold.StartWorkingWithPlanEnhancedAsync(planService: null, maxIterations: 2); break;
        }

        model.FirstPrompt.Should().Contain(Constraints + Changed + Dependencies);
        model.FirstPrompt.Should().NotContain("A menu page.\n", "the old text is replaced, not kept beside the new");
    }

    [Fact]
    public async Task A_plans_file_list_replaces_only_the_structure_section()
    {
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers =
            [
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = ["all"], Configuration = new()
                }
            ]
        };
        var repo = new SqlProjectRepository(Path.Combine(_dir, "koboldlair.db"));
        await repo.InitializeAsync();
        var providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
        var drakes = new DrakeFactory(new KoboldFactory(repo, NullLoggerFactory.Instance, config), providers, config,
            NullLoggerFactory.Instance, projectRepository: repo);
        var projects = new ProjectService(repo, new WyvernFactory(providers, repo, config), NullLogger<ProjectService>.Instance,
            new GitService(), config, drakes);

        var folder = Path.Combine(_dir, "menu");
        Directory.CreateDirectory(Path.Combine(folder, "tasks"));
        var spec = Path.Combine(folder, "specification.md");
        File.WriteAllText(spec, Original);
        File.WriteAllText(Path.Combine(folder, "analysis.json"),
            "{\"projectName\":\"menu\",\"areas\":[{\"name\":\"ui\",\"tasks\":[{\"id\":\"ui-1\",\"name\":\"page\",\"description\":\"Write menu.html\",\"agentType\":\"html\"}]}]," +
            "\"structure\":{\"existingFiles\":[\"menu.html\",\"prices.css\",\"old/notes.txt\"]}}");
        File.WriteAllText(Path.Combine(folder, "wyrm-recommendation.json"), "{\"constraints\":[\"No CSS frameworks\"],\"outOfScope\":[]}");
        var project = projects.RegisterProject("menu", spec, Guid.NewGuid().ToString());
        project.Paths.Output = folder;
        project.Status = ProjectStatus.InProgress;
        repo.Update(project);
        var taskFile = Path.Combine(folder, "tasks", "ui-tasks.md");
        var tracker = new TaskTracker();
        tracker.AddTask("[ui-1] Write menu.html");
        tracker.SaveToFile(taskFile);

        var drake = drakes.CreateDrake(taskFile, "menu:ui", specificationPath: spec, projectId: project.Id);
        await drake.ReloadTasksFromFileAsync();
        var kobold = (await drake.SummonKoboldAsync(drake.GetUnassignedTasks().Single().Task, "html"))!;
        kobold.SpecificationContext.Should().Contain("PROJECT CONSTRAINTS").And.Contain("### Existing Files (3 files)");

        kobold.ImplementationPlan = new KoboldImplementationPlan
        {
            Steps = [new ImplementationStep { Index = 1, Title = "write the page", FilesToModify = ["menu.html"] }]
        };
        drake.UpdateKoboldSpecificationWithPlan(kobold);

        kobold.SpecificationContext.Should().Contain("PROJECT CONSTRAINTS", "the plan's file list changes only the structure")
            .And.Contain(Original)
            .And.Contain("### Relevant Files")
            .And.NotContain("### Existing Files");
        drakes.RemoveAllDrakesForProject(project.Id);
    }
}
