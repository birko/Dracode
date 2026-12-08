using Birko.AI.Tools;
using Birko.Helpers;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// A project's commands run in its sandbox (TASK-245): always with the clean environment; under bubblewrap where it runs,
/// with the project's folder, an imported project's source and (in relaxed mode) the granted paths writable, and the
/// network off in strict mode; refused when bubblewrap is missing and the server requires a boundary; and a real
/// command run through it (a build's echo, the server's secrets) behaves so.
/// </summary>
public class ProjectCommandSandboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_projsandbox_{Guid.NewGuid():N}");
    private string Folder => Path.Combine(_dir, "shop");

    public ProjectCommandSandboxTests() => Directory.CreateDirectory(Path.Combine(_dir, "shop", "workspace"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private Project Project(string mode, string? source = null, params string[] granted)
    {
        var project = new Project { Name = "shop", OwnerId = "o", Paths = { Output = Folder } };
        project.Security.SandboxMode = mode;
        project.Security.AllowedExternalPaths.AddRange(granted);
        if (source != null)
        {
            project.Metadata["IsExistingProject"] = "true";
            project.Metadata["SourcePath"] = source;
        }
        return project;
    }

    private static ProcessRunRequest Request(string workspace) => new("dotnet", []) { RawArguments = "build", WorkingDirectory = workspace };

    [Fact]
    public void Without_bubblewrap_a_command_gets_the_clean_environment_and_runs_as_it_is()
    {
        var sandbox = ProjectCommandSandbox.For(Project("workspace"), requireBoundary: false, bubblewrapAvailable: () => false);

        var prepared = sandbox.Prepare(Request(Path.Combine(Folder, "workspace")));

        prepared.FileName.Should().Be("dotnet");
        prepared.InheritEnvironment.Should().BeFalse();
        prepared.Environment!["HOME"].Should().StartWith(Path.Combine(Folder, ".sandbox"));
    }

    [Fact]
    public void Without_bubblewrap_and_a_required_boundary_the_command_is_refused()
    {
        var sandbox = ProjectCommandSandbox.For(Project("workspace"), requireBoundary: true, bubblewrapAvailable: () => false);

        var run = () => sandbox.Prepare(Request(Path.Combine(Folder, "workspace")));

        run.Should().Throw<InvalidOperationException>().WithMessage("*RequireCommandSandbox*");
    }

    [Fact]
    public void With_bubblewrap_the_command_runs_inside_it_with_the_clean_environment()
    {
        var sandbox = ProjectCommandSandbox.For(Project("workspace"), requireBoundary: true, bubblewrapAvailable: () => true);

        var prepared = sandbox.Prepare(Request(Path.Combine(Folder, "workspace")));

        prepared.FileName.Should().Be(BubblewrapSandbox.Executable);
        prepared.InheritEnvironment.Should().BeFalse();
        prepared.Environment!.Keys.Should().NotContain("KOBOLDLAIR_MASTER_KEY");
    }

    [Theory]
    [InlineData("workspace", false)]
    [InlineData("relaxed", true)]
    [InlineData("strict", false)]
    public void Granted_paths_are_writable_only_in_relaxed_mode(string mode, bool granted)
    {
        var assets = Path.Combine(_dir, "assets");
        var sandbox = ProjectCommandSandbox.For(Project(mode, null, assets), requireBoundary: false, bubblewrapAvailable: () => true);

        sandbox.WritablePaths[0].Should().Be(Path.GetFullPath(Folder));
        sandbox.WritablePaths.Contains(Path.GetFullPath(assets)).Should().Be(granted);
    }

    [Fact]
    public void An_imported_projects_source_folder_is_writable()
    {
        var source = Path.Combine(_dir, "callers-repo");
        var sandbox = ProjectCommandSandbox.For(Project("workspace", source), requireBoundary: false, bubblewrapAvailable: () => true);

        sandbox.WritablePaths.Should().Contain(Path.GetFullPath(source));
    }

    [Theory]
    [InlineData("workspace", true)]
    [InlineData("strict", false)]
    public void The_network_follows_the_mode(string mode, bool network)
    {
        var sandbox = ProjectCommandSandbox.For(Project(mode), requireBoundary: false, bubblewrapAvailable: () => true);

        var args = string.Join(" ", new BubblewrapSandbox(new BubblewrapOptions()).WrapperArguments(null));
        args.Should().Contain("--unshare-net", "bubblewrap's default is no network");
        var prepared = sandbox.Prepare(Request(Path.Combine(Folder, "workspace")));
        (prepared.RawArguments ?? string.Join(" ", prepared.Arguments)).Contains("--unshare-net").Should().Be(!network);
    }

    [Fact]
    public async Task A_real_command_through_the_sandbox_does_not_see_the_servers_secrets()
    {
        Environment.SetEnvironmentVariable("KL_TASK245_SECRET", "do-not-leak");
        try
        {
            var sandbox = ProjectCommandSandbox.For(Project("workspace"), requireBoundary: false, bubblewrapAvailable: () => false);
            var request = OperatingSystem.IsWindows()
                ? new ProcessRunRequest("cmd.exe", []) { RawArguments = "/c set", WorkingDirectory = Path.Combine(Folder, "workspace") }
                : new ProcessRunRequest("/bin/sh", ["-c", "env"]) { WorkingDirectory = Path.Combine(Folder, "workspace") };

            var result = await ProcessRunner.RunAsync(sandbox.Prepare(request));

            result.ExitCode.Should().Be(0, result.StandardError);
            result.StandardOutput.Should().NotContain("do-not-leak").And.Contain(Path.Combine(Folder, ".sandbox"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("KL_TASK245_SECRET", null);
        }
    }
}
