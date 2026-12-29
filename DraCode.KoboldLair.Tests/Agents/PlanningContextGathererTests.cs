using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// TASK-334 (CR-43): what a task's planner is given about its workspace is <see cref="PlanningContextGatherer"/>'s, out
/// of <c>Kobold.EnsurePlanAsync</c>: the workspace's files, its modules' public APIs merged with other branches', and
/// what the shared planning context knows. The planner's own use of it stays covered through <c>EnsurePlanAsync</c>
/// (<c>KoboldPlannerReadToolsTests</c>, <c>TaskRefinementTests</c>).
/// </summary>
public class PlanningContextGathererTests : IDisposable
{
    private const string ProjectId = "proj-gather";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dracode_gather_{Guid.NewGuid():N}");
    private string Workspace => Path.Combine(_root, "ws");

    public PlanningContextGathererTests() => Directory.CreateDirectory(Path.Combine(_root, "ws"));

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(Workspace, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private SharedPlanningContextService Shared()
    {
        var projects = new ProjectRepository(_root);
        projects.Add(new Project { Id = ProjectId, Name = "gather", OwnerId = "o", Paths = { Output = _root } });
        return new SharedPlanningContextService(_root,
            new KoboldPlanService(_root, projectRepository: projects, debounceIntervalMs: 0), projects);
    }

    [Fact]
    public void Each_language_gives_its_public_api_by_path_relative_to_the_workspace()
    {
        Write("src/store.ts", "import x from 'y';\nexport function save(task: Task): void {}\nfunction hidden() {}\n");
        Write("src/Store.cs", "namespace N;\npublic class Store\n{\n    public void Save(Task t) { }\n    private void Hidden() { }\n}\n");
        Write("app/store.py", "def save(task):\n    pass\ndef _hidden():\n    pass\nclass Store:\n    pass\n");
        Write("node_modules/lib/index.js", "export const ignored = 1;\n");
        Write("README.md", "export nothing\n");

        var apis = PlanningContextGatherer.ExtractModuleApis(Workspace);

        apis.Keys.Should().BeEquivalentTo(["src/store.ts", "src/Store.cs", "app/store.py"]);
        apis["src/store.ts"].Should().Equal("export function save(task: Task): void {}");
        apis["src/Store.cs"].Should().Equal("public class Store", "public void Save(Task t) { }");
        apis["app/store.py"].Should().Equal("def save(task):", "class Store:");
    }

    [Fact]
    public void A_file_gives_at_most_twenty_signatures_each_cut_at_120_characters()
    {
        var lines = Enumerable.Range(1, 25).Select(i => $"export const value{i} = {i};").ToList();
        lines.Add("export const long = '" + new string('x', 200) + "';");

        var signatures = PlanningContextGatherer.ExtractApiSignaturesFromContent(string.Join("\n", lines), ".ts");

        signatures.Should().HaveCount(20);
        PlanningContextGatherer.ExtractApiSignaturesFromContent(lines[^1], ".ts").Single()
            .Should().HaveLength(123).And.EndWith("...");
    }

    [Fact]
    public async Task Without_a_shared_context_it_gives_the_workspace_files_and_their_apis_only()
    {
        Write("src/store.ts", "export function save(): void {}\n");

        var context = await new PlanningContextGatherer(Workspace, ProjectId, "t-1", "typescript", null, null).GatherAsync();

        context.WorkspaceFiles.Should().ContainSingle(f => f.Replace('\\', '/').EndsWith("src/store.ts"));
        context.ModuleApis!.Keys.Should().Equal("src/store.ts");
        context.FilesInUse.Should().BeNull();
        context.SimilarTaskInsights.Should().BeNull();
        context.BestPractices.Should().BeNull();
    }

    [Fact]
    public async Task Another_branchs_apis_are_added_and_the_workspaces_own_win()
    {
        Write("src/store.ts", "export function save(): void {}\n");
        var shared = Shared();
        await shared.RegisterModuleExportsAsync(ProjectId, "src/store.ts", ["export function saveOld(): void {}"]);
        await shared.RegisterModuleExportsAsync(ProjectId, "src/api.ts", ["export function serve(): void {}"]);

        var context = await new PlanningContextGatherer(Workspace, ProjectId, "t-1", "typescript", null, shared).GatherAsync();

        context.ModuleApis!["src/store.ts"].Should().Equal("export function save(): void {}");
        context.ModuleApis["src/api.ts"].Should().Equal("export function serve(): void {}");
    }

    [Fact]
    public async Task With_a_shared_context_it_gives_the_files_in_use_and_what_was_learned()
    {
        Write("src/store.ts", "export function save(): void {}\n");

        var context = await new PlanningContextGatherer(Workspace, ProjectId, "t-1", "typescript", Shared(), null).GatherAsync();

        context.FilesInUse.Should().NotBeNull();
        context.FileMetadata.Should().NotBeNull();
        context.RelatedPlans.Should().NotBeNull();
        context.SimilarTaskInsights.Should().NotBeNull();
        context.BestPractices.Should().NotBeNull();
    }

    [Fact]
    public async Task A_missing_workspace_gives_no_files_and_no_apis()
    {
        var context = await new PlanningContextGatherer(Path.Combine(_root, "none"), ProjectId, "t-1", "coding", null, null)
            .GatherAsync();

        context.WorkspaceFiles.Should().BeNull();
        context.ModuleApis.Should().BeNull();
    }

    // --- TASK-336 (FIELD-061): the filter matched substrings of the full path ---------------------------------------

    [Theory]
    [InlineData("latest-shop")]
    [InlineData("contest-app")]
    [InlineData("cabinet")]
    [InlineData("objects")]
    public void A_workspace_under_a_folder_whose_name_holds_test_bin_or_obj_still_gives_its_apis(string folder)
    {
        var workspace = Path.Combine(_root, folder, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        File.WriteAllText(Path.Combine(workspace, "src", "store.ts"), "export function save(): void {}\n");

        PlanningContextGatherer.ExtractModuleApis(workspace).Keys.Should().Equal("src/store.ts");
    }

    [Theory]
    [InlineData("src/contest.ts", true)]
    [InlineData("src/Subject.cs", true)]
    [InlineData("app/robin.py", true)]
    [InlineData("src/Contest.cs", true)]
    [InlineData("src/latest/feed.ts", true)]
    [InlineData("src/store.test.ts", false)]
    [InlineData("src/store.spec.js", false)]
    [InlineData("tests/store.ts", false)]
    [InlineData("src/__tests__/store.ts", false)]
    [InlineData("Shop.Tests/StoreTests.cs", false)]
    [InlineData("src/StoreTests.cs", false)]
    [InlineData("app/test_store.py", false)]
    [InlineData("app/store_test.py", false)]
    [InlineData("node_modules/lib/index.js", false)]
    [InlineData("src/bin/Debug/Store.cs", false)]
    [InlineData("src/obj/Store.cs", false)]
    [InlineData(".git/hooks/pre.js", false)]
    [InlineData(".worktrees/feature-x/src/Store.cs", false)]
    public void A_file_is_module_source_by_its_folder_and_file_names_not_by_letters_in_them(string path, bool source)
    {
        PlanningContextGatherer.IsModuleSource(path).Should().Be(source);
    }
}
