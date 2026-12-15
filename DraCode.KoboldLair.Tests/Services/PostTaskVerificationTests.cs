using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Orchestrators;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-278: Drake's check after each task runs Wyrm's steps in the project's command sandbox, as the project-wide
/// verification does; it used to start them with the server's environment and reach.
/// </summary>
public class PostTaskVerificationTests : IDisposable
{
    private readonly string _project = Path.Combine(Path.GetTempPath(), $"dracode_posttask_{Guid.NewGuid():N}");
    private readonly string _workspace;

    public PostTaskVerificationTests()
    {
        _workspace = Path.Combine(_project, "workspace");
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_project, recursive: true); } catch { }
    }

    private static bool PosixShell => !VerificationShell.Describe().StartsWith("powershell", StringComparison.OrdinalIgnoreCase);

    // The clean environment of every OS; bubblewrap is left out so the test means the same everywhere
    private ProjectCommandSandbox Sandbox(bool requireBoundary = false) =>
        new(_project, [], allowNetwork: true, requireBoundary, bubblewrapAvailable: () => false);

    private static VerificationStepDefinition Step(string command, string criteria = "exit_code_0", int timeout = 60) => new()
    {
        CheckType = "test",
        Command = command,
        Priority = "Critical",
        SuccessCriteria = criteria,
        TimeoutSeconds = timeout,
        Description = command,
    };

    private Task<bool> Run(VerificationStepDefinition step, bool requireBoundary = false) =>
        Drake.RunVerificationStepsAsync([step], _workspace, Sandbox(requireBoundary), logger: null);

    [Fact]
    public async Task A_step_does_not_see_the_servers_environment()
    {
        if (!PosixShell) return;
        Environment.SetEnvironmentVariable("KL_TASK278_SECRET", "do-not-leak");
        try
        {
            (await Run(Step("echo \"[$KL_TASK278_SECRET]\"", "contains:[]"))).Should().BeTrue();
            (await Run(Step("echo \"[$KL_TASK278_SECRET]\"", "contains:do-not-leak"))).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("KL_TASK278_SECRET", null);
        }
    }

    [Fact]
    public async Task A_step_with_double_quotes_runs_as_written()
    {
        if (!PosixShell) return;
        (await Run(Step("echo \"two  words\"", "contains:two  words"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_step_with_large_output_ends_and_its_failure_counts()
    {
        if (!PosixShell) return;
        // More than a pipe buffer: the old runner waited for exit before reading and hung until its timeout, then
        // skipped the step as timed out, so this failure never counted
        var started = DateTime.UtcNow;
        (await Run(Step("head -c 300000 /dev/zero | tr '\\0' x; exit 3", timeout: 30))).Should().BeFalse();
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task A_failing_step_fails_and_a_passing_one_passes()
    {
        if (!PosixShell) return;
        (await Run(Step("exit 2"))).Should().BeFalse();
        (await Run(Step("true"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_step_the_sandbox_refuses_is_not_run_and_not_counted()
    {
        var marker = Path.Combine(_workspace, "ran.txt");
        var command = PosixShell ? "touch ran.txt; exit 1" : "New-Item ran.txt; exit 1";

        (await Run(Step(command), requireBoundary: true)).Should().BeTrue();
        File.Exists(marker).Should().BeFalse();
    }
}
