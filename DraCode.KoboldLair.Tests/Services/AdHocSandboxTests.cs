using Birko.AI.Tools;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// Where an ad-hoc run's Kobold may read and write (TASK-041): its options (as <c>AdHocRunModeHandler</c> builds them,
/// through <see cref="ProviderConfigurationService.GetProviderSettingsForKoboldAgentType"/> with the run's worktree) make
/// the worktree its whole sandbox, with no external paths, so Birko's file tools keep it there: a <c>../</c> out of the
/// worktree, even into the caller's own folder that holds it, is refused. A project run keeps its workspace and the
/// project's granted paths, as before.
/// </summary>
public class AdHocSandboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dracode_adhoc_sandbox_{Guid.NewGuid():N}");
    private readonly ProviderConfigurationService _providers;

    public AdHocSandboxTests()
    {
        Directory.CreateDirectory(_dir);
        var config = new KoboldLairConfiguration
        {
            ProjectsPath = _dir,
            DefaultProvider = "ollama",
            Providers = new()
            {
                new ProviderConfig
                {
                    Name = "ollama", Type = "ollama", DefaultModel = "m1",
                    IsEnabled = true, RequiresApiKey = false, CompatibleAgents = new() { "all" }, Configuration = new()
                }
            }
        };
        _providers = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(config), Path.Combine(_dir, "user-settings.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>The caller's folder and the run's worktree inside it, where the ad-hoc handler puts it.</summary>
    private (string Cwd, string Worktree) AdHocLayout()
    {
        var cwd = Path.Combine(_dir, "callers-repo");
        var worktree = Path.Combine(cwd, ".koboldlair", ".worktrees", "r-0123");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(Path.Combine(cwd, "secret.txt"), "the caller's own file");
        return (cwd, worktree);
    }

    private static async Task<string> Write(Birko.AI.AgentOptions options, string path, string content = "x") =>
        await new WriteFileTool { Options = options }.ExecuteAsync(options.WorkingDirectory!,
            new Dictionary<string, object> { ["file_path"] = path, ["content"] = content });

    private static async Task<string> Read(Birko.AI.AgentOptions options, string path) =>
        await new ReadFileTool { Options = options }.ExecuteAsync(options.WorkingDirectory!,
            new Dictionary<string, object> { ["file_path"] = path });

    [Fact]
    public void An_ad_hoc_runs_sandbox_is_its_worktree_and_nothing_else()
    {
        var (_, worktree) = AdHocLayout();

        var (_, _, options) = _providers.GetProviderSettingsForKoboldAgentType("coding", worktree);

        options.WorkingDirectory.Should().Be(worktree);
        options.AllowedExternalPaths.Should().BeEmpty("an ad-hoc run is given no path outside its worktree");
    }

    [Fact]
    public async Task An_ad_hoc_run_reads_and_writes_in_its_worktree()
    {
        var (_, worktree) = AdHocLayout();
        var (_, _, options) = _providers.GetProviderSettingsForKoboldAgentType("coding", worktree);

        (await Write(options, Path.Combine("src", "app.py"), "print('hi')")).Should().NotContain("denied");
        File.ReadAllText(Path.Combine(worktree, "src", "app.py")).Should().Be("print('hi')");
        (await Read(options, Path.Combine("src", "app.py"))).Should().Contain("print('hi')");
    }

    [Theory]
    [InlineData("../../../secret.txt")]
    [InlineData("../../../escaped.txt")]
    [InlineData("../../../../outside.txt")]
    public async Task An_ad_hoc_run_cannot_leave_its_worktree(string path)
    {
        var (cwd, worktree) = AdHocLayout();
        var (_, _, options) = _providers.GetProviderSettingsForKoboldAgentType("coding", worktree);

        (await Write(options, path)).Should().Contain("Access denied");
        (await Read(options, path)).Should().Contain("Access denied");
        File.ReadAllText(Path.Combine(cwd, "secret.txt")).Should().Be("the caller's own file", "the caller's folder is outside the worktree");
        File.Exists(Path.Combine(cwd, "escaped.txt")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "outside.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task An_ad_hoc_run_cannot_reach_an_absolute_path_outside_its_worktree()
    {
        var (cwd, worktree) = AdHocLayout();
        var (_, _, options) = _providers.GetProviderSettingsForKoboldAgentType("coding", worktree);

        (await Read(options, Path.Combine(cwd, "secret.txt"))).Should().Contain("Access denied");
    }

    [Fact]
    public async Task A_project_run_keeps_its_workspace_and_its_granted_paths()
    {
        var workspace = Path.Combine(_dir, "shop", "workspace");
        var granted = Path.Combine(_dir, "shared-assets");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(granted);
        var (_, _, options) = _providers.GetProviderSettingsForKoboldAgentType("coding", workspace);
        options.AllowedExternalPaths = new List<string> { granted }; // as Drake sets the project's grants

        (await Write(options, "index.html")).Should().NotContain("denied");
        (await Write(options, Path.Combine(granted, "logo.svg"))).Should().NotContain("denied");
        (await Write(options, Path.Combine("..", "..", "elsewhere.txt"))).Should().Contain("Access denied");
    }
}
