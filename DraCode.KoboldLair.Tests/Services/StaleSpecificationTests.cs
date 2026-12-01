using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A copy of a specification held since it was loaded never saves over what changed on disk meanwhile (TASK-244): a
/// definition written from an answer (TASK-207), a REST edit, another Dragon session's change, or a feature added while
/// Wyvern analysed. Dragon's feature tools change a fresh load; Dragon's specification update is refused when the text
/// moved on, with the current text in the reply; Wyvern re-applies only what it changed. The version never goes back.
/// </summary>
public class StaleSpecificationTests : IDisposable
{
    private const string Name = "shop";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dracode_stale_spec_{Guid.NewGuid():N}");

    public StaleSpecificationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SpecificationService Specs() => new(_root);

    /// <summary>One Dragon session's tools over its own cache of loaded specifications.</summary>
    private sealed class Session(string root)
    {
        public Dictionary<string, Specification> Cache { get; } = new();
        public SpecificationManagementTool Spec => new(Cache, projectsPath: root);
        public FeatureManagementTool Features => new(Cache);
        public DeleteFeatureTool Delete => new(Cache);

        public Task<string> Run(Tool tool, params (string Key, object Value)[] args) =>
            tool.ExecuteAsync(".", args.ToDictionary(a => a.Key, a => a.Value));

        public Task<string> Load() => Run(Spec, ("action", "load"), ("name", Name));
        public Task<string> Update(string content) => Run(Spec, ("action", "update"), ("name", Name), ("content", content));
        public async Task<string> AddFeature(string feature)
        {
            var reply = await Run(Features, ("action", "create"), ("specification_name", Name),
                ("feature_name", feature), ("description", $"{feature} described"));
            reply.Should().StartWith("✅", "the tool must have created the feature");
            return reply;
        }
    }

    private Session NewSession() => new(_root);

    private async Task SeedAsync() => await Specs().SaveContentAsync(Name, "# Shop\n\nSells tea.\n");

    /// <summary>A feature added the way the REST endpoint adds one (TASK-075).</summary>
    private Task AddOverRestAsync(string feature) =>
        Specs().WithSpecificationAsync(Name, async spec =>
        {
            spec!.WithFeatures(f => f.Add(new Feature { Name = feature, Description = "from REST", Status = FeatureStatus.Draft }));
            await SpecificationService.PersistFeaturesAsync(spec);
            return true;
        });

    private async Task<Specification> OnDiskAsync() => (await Specs().LoadByNameAsync(Name))!;

    private static IEnumerable<string> FeatureNames(Specification spec) => spec.Features.Select(f => f.Name);

    [Fact]
    public async Task A_definition_written_after_Dragon_loaded_survives_Dragons_next_update()
    {
        await SeedAsync();
        var dragon = NewSession();
        await dragon.Load();
        await Specs().AppendDefinitionAsync(Name, "Opening hours?", "9 to 5");
        var version = (await OnDiskAsync()).Version;

        var reply = await dragon.Update("# Shop\n\nSells tea and cake.\n");

        reply.Should().Contain("changed since").And.Contain("9 to 5", "the reply carries the current text to redo the change on");
        (await OnDiskAsync()).Content.Should().Contain("9 to 5");
        (await OnDiskAsync()).Version.Should().Be(version, "nothing was saved");
        dragon.Cache[Name].Content.Should().Contain("9 to 5", "the session's copy is refreshed");

        var redone = await dragon.Update("# Shop\n\nSells tea and cake.\n\n## Definitions\n\n- Opening hours? — 9 to 5\n");

        redone.Should().Contain("updated successfully");
        var stored = await OnDiskAsync();
        stored.Content.Should().Contain("cake").And.Contain("9 to 5");
        stored.Version.Should().Be(version + 1, "the version goes on from the file's, never back");
    }

    [Fact]
    public async Task A_feature_added_over_REST_survives_Dragons_feature_change()
    {
        await SeedAsync();
        var dragon = NewSession();
        await dragon.Load();
        await AddOverRestAsync("Gift cards");

        await dragon.AddFeature("Loyalty points");

        FeatureNames(await OnDiskAsync()).Should().BeEquivalentTo("Gift cards", "Loyalty points");
    }

    [Fact]
    public async Task A_feature_added_over_REST_survives_Dragons_specification_update()
    {
        await SeedAsync();
        var dragon = NewSession();
        await dragon.Load();
        await AddOverRestAsync("Gift cards");

        (await dragon.Update("# Shop\n\nSells tea and cake.\n")).Should().Contain("updated successfully");

        FeatureNames(await OnDiskAsync()).Should().Equal("Gift cards");
    }

    [Fact]
    public async Task A_feature_added_over_REST_survives_Dragon_deleting_another()
    {
        await SeedAsync();
        var dragon = NewSession();
        await dragon.Load();
        await dragon.AddFeature("Old idea");
        await AddOverRestAsync("Gift cards");

        (await dragon.Run(dragon.Delete, ("specification_name", Name), ("feature_name", "Old idea"), ("confirm", "yes")))
            .Should().NotStartWith("Error");

        FeatureNames(await OnDiskAsync()).Should().Equal("Gift cards");
    }

    [Fact]
    public async Task Two_Dragon_sessions_on_one_project_keep_each_others_features()
    {
        await SeedAsync();
        var first = NewSession();
        var second = NewSession();
        await first.Load();
        await second.Load();

        await first.AddFeature("Loyalty points");
        await second.AddFeature("Gift cards");

        FeatureNames(await OnDiskAsync()).Should().BeEquivalentTo("Loyalty points", "Gift cards");
    }

    [Fact]
    public async Task A_REST_text_change_after_Dragon_loaded_refuses_Dragons_update_and_the_version_never_goes_back()
    {
        await SeedAsync();
        var dragon = NewSession();
        await dragon.Load();
        await Specs().SaveContentAsync(Name, "# Shop\n\nSells tea and coffee.\n");
        var version = (await OnDiskAsync()).Version;

        (await dragon.Update("# Shop\n\nSells tea and cake.\n")).Should().Contain("changed since").And.Contain("coffee");
        (await dragon.Update("# Shop\n\nSells tea, coffee and cake.\n")).Should().Contain("updated successfully");

        (await OnDiskAsync()).Version.Should().Be(version + 1);
    }

    /// <summary>Answers the analysis with one task for feature f1; while it "thinks" the first time, a feature is added over REST.</summary>
    private sealed class MeanwhileProvider(Func<Task> meanwhile) : ILlmProvider
    {
        private const string Reply =
            "{\"projectName\":\"shop\",\"areas\":[{\"name\":\"cli\",\"tasks\":[{\"id\":\"cli-1\",\"name\":\"menu\",\"description\":\"Write menu.py\",\"agentType\":\"python\",\"featureId\":\"f1\"}]}]}";

        public string Name => "canned";
        public Action<string, string>? MessageCallback { get; set; }

        private bool _done;

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            // Only during the analysis call: Wyvern asks again after saving (the structure), which must not re-add it
            if (!_done)
            {
                _done = true;
                await meanwhile();
            }
            return new LlmResponse { StopReason = "end_turn", Content = new List<ContentBlock> { new() { Type = "text", Text = Reply } } };
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_feature_added_while_Wyvern_analysed_survives_and_Wyverns_assignment_is_kept()
    {
        await SeedAsync();
        await Specs().WithSpecificationAsync(Name, async spec =>
        {
            spec!.WithFeatures(f => f.Add(new Feature { Id = "f1", Name = "Menu", Description = "menu.py", Status = FeatureStatus.Ready }));
            await SpecificationService.PersistFeaturesAsync(spec);
            return true;
        });
        var folder = Specs().ResolveProjectFolder(Name);
        var specPath = Path.Combine(folder, SpecificationService.SpecFileName);
        var spec = await ProjectService.LoadSpecificationForAnalysisAsync(new Project { Name = Name, Paths = { Specification = specPath } });
        var options = new AgentOptions { WorkingDirectory = folder, Verbose = false };
        var wyvern = new Wyvern(Name, specPath, new WyvernAgent(new MeanwhileProvider(() => AddOverRestAsync("Gift cards")), options),
            "canned", new Dictionary<string, string>(), options, folder);

        await wyvern.AnalyzeProjectAsync(spec);

        var stored = await OnDiskAsync();
        FeatureNames(stored).Should().BeEquivalentTo("Menu", "Gift cards");
        var menu = stored.Features.Single(f => f.Id == "f1");
        menu.Status.Should().Be(FeatureStatus.AssignedToWyvern);
        menu.TaskIds.Should().Contain("cli-1");
        stored.Features.Single(f => f.Name == "Gift cards").Status.Should().Be(FeatureStatus.Draft);
    }
}
