using System.Text.Json;
using Birko.AI.Models;
using Birko.AI.Orchestration.Models;
using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-314: the plan files, the plan index, the conversation checkpoints and <c>planning-context.json</c> were written
/// with <c>File.WriteAllTextAsync</c>, which truncates the file in place first, so a kill mid-write left them cut off. A
/// cut-off index was then read as empty, and the next plan save wrote back an index holding only that plan: every other
/// task's entry, and the lookup of its conversation checkpoint, was lost. They are now written through a temp file
/// swapped in, an unreadable index is rebuilt from the plan files, and an unreadable planning context is set aside.
/// </summary>
public class PlanFilesAtomicSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_planfiles_{Guid.NewGuid():N}");
    private const string ProjectId = "proj-atomic";

    public PlanFilesAtomicSaveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string PlansDir => Path.Combine(_dir, "kobold-plans");
    private string IndexPath => Path.Combine(PlansDir, "plan-index.json");

    private ProjectRepository Projects()
    {
        var projects = new ProjectRepository(_dir);
        projects.Add(new Project { Id = ProjectId, Name = "atomic", OwnerId = "o", Paths = { Output = _dir } });
        return projects;
    }

    private KoboldPlanService NewService() => new(_dir, projectRepository: Projects(), debounceIntervalMs: 0);

    private static KoboldImplementationPlan Plan(string taskId, int steps = 2) => new()
    {
        ProjectId = ProjectId, TaskId = taskId, TaskDescription = "[api-1] Build the API",
        Steps = Enumerable.Range(1, steps).Select(i => new ImplementationStep
        {
            Index = i, Title = $"step {i}", Description = new string('d', 300)
        }).ToList()
    };

    private static bool ParsesAsJson(string text)
    {
        try { JsonDocument.Parse(text).Dispose(); return true; }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// A reader looping beside repeated saves: a save that truncates the file and rewrites it in place shows it an empty
    /// or partial file, a save that swaps a finished temp file in shows the old file or the new one.
    /// </summary>
    private static async Task NeverTorn(string path, Func<Task> save, Func<string, bool> whole)
    {
        await save();
        var torn = 0;
        var reads = 0;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var text = new StreamReader(stream);
                    var content = text.ReadToEnd();
                    reads++;
                    if (!whole(content))
                        torn++;
                }
                catch (IOException) { } // the swap's moment: the name is being replaced
                catch (UnauthorizedAccessException) { }
            }
        });

        for (var i = 0; i < 12; i++)
        {
            try { await save(); }
            catch (UnauthorizedAccessException) { } // Windows refuses a swap over a file the reader holds open
            catch (IOException) { }
        }
        stop.Cancel();
        await reader;

        reads.Should().BeGreaterThan(0);
        torn.Should().Be(0, $"a reader of {Path.GetFileName(path)} must see the old file or the new one whole");
    }

    [Fact]
    public async Task The_plan_file_is_never_seen_cut_off()
    {
        var plans = NewService();
        var plan = Plan("t-big", steps: 3000);

        await plans.SavePlanAsync(plan);
        var json = Directory.GetFiles(PlansDir, "*-plan.json").Single();

        await NeverTorn(json, () => plans.SavePlanAsync(plan), ParsesAsJson);
    }

    [Fact]
    public async Task The_plan_markdown_is_never_seen_cut_off()
    {
        var plans = NewService();
        var plan = Plan("t-md", steps: 3000);
        await plans.SavePlanAsync(plan);
        var md = Directory.GetFiles(PlansDir, "*-plan.md").Single();
        var lastLine = File.ReadAllText(md).TrimEnd().Split('\n')[^1];

        await NeverTorn(md, () => plans.SavePlanAsync(plan), text => text.TrimEnd().EndsWith(lastLine, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_plan_index_is_never_seen_cut_off()
    {
        var plans = NewService();
        var plan = Plan("t-index");
        await plans.SavePlanAsync(plan);
        // A large index, so each save rewrites a large file
        var index = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath))!;
        for (var i = 0; i < 20_000; i++)
            index[$"task-{i:D5}"] = $"plan-file-name-for-task-{i:D5}";
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(index));

        await NeverTorn(IndexPath, () => plans.SavePlanAsync(plan), ParsesAsJson);
    }

    [Fact]
    public async Task The_conversation_checkpoint_is_never_seen_cut_off()
    {
        var plans = NewService();
        var plan = Plan("t-checkpoint");
        await plans.SavePlanAsync(plan);
        var conversation = Enumerable.Range(0, 40).Select(i => new Message
        {
            Role = i % 2 == 0 ? "user" : "assistant", Content = new string((char)('a' + i % 26), 20_000)
        }).ToList();
        await plans.SaveConversationCheckpointAsync(plan, conversation);
        var checkpoint = Directory.GetFiles(PlansDir, "*-context.json").Single();

        await NeverTorn(checkpoint, () => plans.SaveConversationCheckpointAsync(plan, conversation), ParsesAsJson);
    }

    [Fact]
    public async Task The_planning_context_is_never_seen_cut_off()
    {
        var plans = NewService();
        var context = new SharedPlanningContextService(_dir, plans, Projects());
        var signatures = Enumerable.Range(0, 20_000).Select(i => $"export function f{i}(a: string, b: number): void").ToList();
        var path = Path.Combine(_dir, "planning-context.json");

        await NeverTorn(path, () => context.RegisterModuleExportsAsync(ProjectId, "src/api.ts", signatures), ParsesAsJson);
    }

    [Fact]
    public async Task A_cut_off_index_loses_no_other_task_on_the_next_save()
    {
        var plans = NewService();
        await plans.SavePlanAsync(Plan("t-a"));
        await plans.SavePlanAsync(Plan("t-b"));
        var whole = File.ReadAllText(IndexPath);
        File.WriteAllText(IndexPath, whole[..(whole.Length / 2)]); // what a kill mid-write used to leave

        await plans.SavePlanAsync(Plan("t-c"));

        var index = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath))!;
        index.Keys.Should().BeEquivalentTo(["t-a", "t-b", "t-c"], "the index is rebuilt from the plan files, never read as empty");
        (await NewService().LoadPlanAsync(ProjectId, "t-a")).Should().NotBeNull("a plan stays reachable through the index");
    }

    /// <summary>TASK-403: the index was read and written under two locks, and a save between them was lost.</summary>
    [Fact]
    public async Task Tasks_saving_or_deleting_their_plans_at_once_keep_each_others_index_entries()
    {
        var plans = NewService();
        await plans.SavePlanAsync(Plan("gone"));
        var tasks = Enumerable.Range(1, 30).Select(i => $"t-{i}").ToList();

        await Task.WhenAll(tasks.Select(t => Task.Run(() => plans.SavePlanAsync(Plan(t))))
            .Append(Task.Run(() => plans.DeletePlanAsync(ProjectId, "gone"))));

        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath))!.Keys
            .Should().BeEquivalentTo(tasks);
    }

    [Fact]
    public async Task A_cut_off_planning_context_is_kept_aside_not_saved_over()
    {
        var path = Path.Combine(_dir, "planning-context.json");
        const string cutOff = "{\"projectId\":\"proj-atomic\",\"moduleApiRegistry\":{\"src/a.ts\":[\"export functi";
        File.WriteAllText(path, cutOff);
        var context = new SharedPlanningContextService(_dir, NewService(), Projects());

        await context.RegisterModuleExportsAsync(ProjectId, "src/b.ts", ["export const b = 1"]);

        File.ReadAllText(path + SharedPlanningContextService.UnreadableSuffix).Should().Be(cutOff);
        ParsesAsJson(File.ReadAllText(path)).Should().BeTrue("the fresh context is written whole beside it");
    }
}
