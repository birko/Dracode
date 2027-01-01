using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using TaskStatus = DraCode.KoboldLair.Models.Tasks.TaskStatus;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A failing verification never files fix tasks without end (TASK-263, found live: 23 fix tasks in 30 minutes for a
/// check that could not pass). A check gets at most <c>MaxFixRounds</c> fixes; a check failing with the same output right
/// after its fix stops at once; a check whose command cannot run here gets no fix at all. When any check gives up, no fix
/// is filed for the others either, and the outcome says which gave up and why.
/// </summary>
public class VerificationFixLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_fixlimit_{Guid.NewGuid():N}");
    private string File => Path.Combine(_dir, "tasks", VerificationFixTasks.FileName);
    private static readonly VerificationFixLimits Three = new(MaxFixRounds: 3);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static VerificationCheck Failed(string type, string output, int exitCode = 1) => new()
    {
        CheckType = type, Command = $"run-{type}", ExitCode = exitCode, Output = output, Passed = false,
        Priority = VerificationCheckPriority.Critical
    };

    /// <summary>Marks every fix task in the file Done, as a finished fix round leaves them.</summary>
    private async Task FinishFixes()
    {
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(File);
        foreach (var t in tracker.GetAllTasks())
            tracker.UpdateTask(t, TaskStatus.Done);
        await tracker.SaveToFileAsync(File);
    }

    [Fact]
    public async Task A_check_gets_at_most_MaxFixRounds_fixes_then_gives_up_naming_the_rounds()
    {
        for (var round = 1; round <= 3; round++)
        {
            var outcome = await VerificationFixTasks.AddAsync(File, [Failed("test", $"assertion failed in round {round}")], Three);
            outcome.Added.Should().ContainSingle($"round {round} is within the cap");
            outcome.GaveUp.Should().BeEmpty();
            await FinishFixes();
        }

        var fourth = await VerificationFixTasks.AddAsync(File, [Failed("test", "assertion failed in round 4")], Three);

        fourth.Added.Should().BeEmpty();
        fourth.GaveUp.Should().ContainSingle().Which.Reason.Should().Contain("3 fix rounds");
    }

    [Fact]
    public async Task A_check_failing_with_the_same_output_right_after_its_fix_gives_up_at_once()
    {
        await VerificationFixTasks.AddAsync(File, [Failed("test", "AssertionError: expected 5\n   got 4")], Three);
        await FinishFixes();

        var again = await VerificationFixTasks.AddAsync(File, [Failed("test", "AssertionError:   expected 5 got 4")], Three);

        again.Added.Should().BeEmpty();
        again.GaveUp.Should().ContainSingle().Which.Reason.Should().Contain("changed nothing");
    }

    [Theory]
    [InlineData(127, "")] // the exit code alone
    [InlineData(1, "bash: pytest: command not found")]
    [InlineData(9009, "'python' is not recognized as an internal or external command")]
    [InlineData(1, "python : The term 'python' is not recognized as the name of a cmdlet")]
    public async Task A_check_whose_command_cannot_run_here_gets_no_fix(int exitCode, string output)
    {
        var outcome = await VerificationFixTasks.AddAsync(File, [Failed("test", output, exitCode)], Three);

        outcome.Added.Should().BeEmpty();
        outcome.GaveUp.Should().ContainSingle().Which.Reason.Should().Contain("cannot run");
    }

    [Fact]
    public async Task When_one_check_gives_up_no_fix_is_filed_for_the_others()
    {
        var outcome = await VerificationFixTasks.AddAsync(File,
            [Failed("lint", "src/a.ts:3 missing semicolon"), Failed("test", "bash: pytest: command not found", 127)], Three);

        outcome.Added.Should().BeEmpty("the project cannot pass while a check gives up, so a fix round would be wasted");
        outcome.GaveUp.Select(g => g.Check.CheckType).Should().Equal("test");
        System.IO.File.Exists(File).Should().BeFalse("nothing was filed");
    }

    [Fact]
    public async Task A_check_whose_fix_is_still_open_is_skipped_as_before()
    {
        await VerificationFixTasks.AddAsync(File, [Failed("test", "first")], Three);

        var again = await VerificationFixTasks.AddAsync(File, [Failed("test", "second")], Three);

        again.Added.Should().BeEmpty();
        again.GaveUp.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_fix_is_over_so_without_limits_the_check_gets_another()
    {
        await VerificationFixTasks.AddAsync(File, [Failed("test", "same")], limits: null);
        var tracker = new TaskTracker();
        await tracker.LoadFromFileAsync(File);
        tracker.UpdateTask(tracker.GetAllTasks().Single(), TaskStatus.Cancelled);
        await tracker.SaveToFileAsync(File);

        (await VerificationFixTasks.AddAsync(File, [Failed("test", "same")], limits: null)).Added.Should().ContainSingle();
    }

    [Fact]
    public async Task Without_limits_the_old_behaviour_stays()
    {
        await VerificationFixTasks.AddAsync(File, [Failed("test", "same")], limits: null);
        await FinishFixes();

        (await VerificationFixTasks.AddAsync(File, [Failed("test", "same")], limits: null)).Added.Should().ContainSingle();
    }
}
