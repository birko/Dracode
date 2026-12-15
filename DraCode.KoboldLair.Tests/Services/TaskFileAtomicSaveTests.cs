using System.Text;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Server.Services;
using FluentAssertions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-291 (CR-18, CR-19). A task file was saved with <c>File.WriteAllText</c>, which truncates the file in place, so a
/// kill mid-write left broken JSON; the load swallowed the parse error and read zero tasks, and the completion count
/// skipped an area that loaded zero, so the project could reach AwaitingVerification with that area's work missing.
/// Now a save goes through a temp file swapped in, a file that does not parse is an error, and the count lists it.
/// </summary>
public class TaskFileAtomicSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_task_atomic_{Guid.NewGuid():N}");

    public TaskFileAtomicSaveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Md(string area) => Path.Combine(_dir, $"{area}-tasks.md");
    private static string Json(string md) => Path.ChangeExtension(md, ".json");

    private static TaskTracker TrackerWith(params (string Text, TaskStatus Status)[] tasks)
    {
        var tracker = new TaskTracker();
        foreach (var (text, status) in tasks)
        {
            var record = tracker.AddTask(text);
            tracker.UpdateTask(record, status);
        }
        return tracker;
    }

    [Theory]
    [InlineData("[{\"Id\":\"a\",\"Task\":\"[api-1] Build")]
    [InlineData("")]
    public async Task A_cut_off_task_file_is_an_error_never_zero_tasks(string cutOff)
    {
        var md = Md("backend");
        TrackerWith(("[api-1] Build the API", TaskStatus.Done)).SaveToFile(md);
        File.WriteAllText(Json(md), cutOff);

        new TaskTracker().Invoking(t => t.LoadFromFile(md)).Should().Throw<TaskFileUnreadableException>()
            .Which.FilePath.Should().Be(Json(md));
        await new TaskTracker().Invoking(t => t.LoadFromFileAsync(md)).Should().ThrowAsync<TaskFileUnreadableException>();
    }

    [Fact]
    public async Task A_reader_never_sees_a_half_written_file_while_saves_run()
    {
        var md = Md("backend");
        var big = new TaskTracker();
        for (var i = 0; i < 800; i++)
            big.AddTask($"[api-{i}] " + new string('x', 400));
        big.SaveToJsonFile(Json(md));

        // A save that truncates the file and rewrites it in place shows a reader an empty or partial file: the window
        // where a kill cut task files off. A save that swaps a finished temp file in shows the old file or the new one.
        var torn = 0;
        var reads = 0;
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var stream = new FileStream(Json(md), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var text = new StreamReader(stream);
                    var content = text.ReadToEnd();
                    reads++;
                    try { System.Text.Json.JsonDocument.Parse(content).Dispose(); }
                    catch (System.Text.Json.JsonException) { torn++; }
                }
                catch (IOException) { } // the swap's moment: the name is being replaced
                catch (UnauthorizedAccessException) { }
            }
        });

        for (var save = 0; save < 12; save++)
        {
            try { big.SaveToJsonFile(Json(md)); }
            catch (UnauthorizedAccessException) { } // Windows refuses a swap over a file the reader holds open; the next one lands
            catch (IOException) { }
        }
        stop.Cancel();
        await reader;

        reads.Should().BeGreaterThan(0);
        torn.Should().Be(0, "a reader must see the old file or the new one whole, never a cut-off one");
        new TaskTracker().LoadFromFile(md).Should().Be(800);
    }

    [Fact]
    public void A_write_interrupted_before_the_swap_leaves_the_old_file_whole()
    {
        var md = Md("backend");
        TrackerWith(("[api-1] Build the API", TaskStatus.Done)).SaveToFile(md);

        // What a kill before the swap leaves: the temp file beside the target, half written. Nothing reads it.
        File.WriteAllText(Path.Combine(_dir, ".backend-tasks.json.k1ll3d.tmp"), "[{\"Id\":\"x\",\"Ta", Encoding.UTF8);

        var tracker = new TaskTracker();
        tracker.LoadFromFile(md).Should().Be(1);
        tracker.GetAllTasks().Single().Status.Should().Be(TaskStatus.Done);
    }

    [Fact]
    public void A_project_with_an_unreadable_area_is_not_finished()
    {
        var backend = Md("backend");
        var frontend = Md("frontend");
        TrackerWith(("[api-1] Build the API", TaskStatus.Done)).SaveToFile(backend);
        TrackerWith(("[ui-1] Build the page", TaskStatus.Unassigned)).SaveToFile(frontend);
        File.WriteAllText(Json(frontend), "[{\"Id\":\"ui");

        var project = new Project { Name = "p" };
        project.Paths.TaskFiles = new Dictionary<string, string> { ["backend"] = backend, ["frontend"] = frontend };

        var count = DrakeExecutionService.CountTasksFromAllFiles(project);

        count.Total.Should().Be(1);
        count.Done.Should().Be(1);
        count.Unreadable.Should().ContainSingle().Which.Area.Should().Be("frontend");
        count.AllDone.Should().BeFalse("the frontend's tasks were not read, so they are not done");
    }

    [Fact]
    public void A_project_with_a_missing_area_file_is_not_finished()
    {
        var backend = Md("backend");
        TrackerWith(("[api-1] Build the API", TaskStatus.Done)).SaveToFile(backend);

        var project = new Project { Name = "p" };
        project.Paths.TaskFiles = new Dictionary<string, string> { ["backend"] = backend, ["frontend"] = Md("frontend") };

        var count = DrakeExecutionService.CountTasksFromAllFiles(project);

        count.Unreadable.Should().ContainSingle().Which.Reason.Should().Be("file not found");
        count.AllDone.Should().BeFalse();
    }

    [Fact]
    public void A_project_whose_areas_are_all_read_and_done_is_finished()
    {
        var backend = Md("backend");
        TrackerWith(("[api-1] Build the API", TaskStatus.Done), ("[api-2] Old idea", TaskStatus.Cancelled)).SaveToFile(backend);

        var project = new Project { Name = "p" };
        project.Paths.TaskFiles = new Dictionary<string, string> { ["backend"] = backend };

        DrakeExecutionService.CountTasksFromAllFiles(project).AllDone.Should().BeTrue();
    }
}
