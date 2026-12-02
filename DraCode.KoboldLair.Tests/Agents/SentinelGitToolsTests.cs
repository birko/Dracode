using System.Diagnostics;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Agents.SubAgents;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// Sentinel's git tools are Birko's (TASK-132), wired with DraCode's project lookup: they find a project's repository by
/// its name, and a merge through git_merge records the feature in the project's CHANGELOG (TASK-216) and says so.
/// </summary>
public class SentinelGitToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-sentinel-{Guid.NewGuid():N}");
    private string Repo => Path.Combine(_dir, "shop");

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch { }
    }

    private static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return output;
    }

    private void Seed()
    {
        Directory.CreateDirectory(Repo);
        Git(Repo, "init", "-q", "-b", "main");
        Git(Repo, "config", "user.email", "t@example.com");
        Git(Repo, "config", "user.name", "t");
        File.WriteAllText(Path.Combine(Repo, "app.js"), "start()\n");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-q", "-m", "init");
        Git(Repo, "checkout", "-q", "-b", "feature/f1-login");
        File.WriteAllText(Path.Combine(Repo, "login.js"), "login()\n");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-q", "-m", "Add login");
        Git(Repo, "checkout", "-q", "main");
    }

    private (SentinelAgent Sentinel, List<(string Project, string Branch)> Merged) Sentinel()
    {
        var merged = new List<(string, string)>();
        var sentinel = new SentinelAgent(new NoProvider(), new GitService(),
            getProjectFolder: name => name == "Shop" ? Repo : null,
            onMerged: (project, branch) => { merged.Add((project, branch)); return Task.FromResult(true); });
        return (sentinel, merged);
    }

    [Fact]
    public void Sentinel_offers_Birkos_four_git_tools()
    {
        Sentinel().Sentinel.Tools.Select(t => (t.Name, t.GetType().Namespace))
            .Should().BeEquivalentTo(new[]
            {
                ("git_status", "Birko.VersionControl.Git.Tools"), ("git_diff", "Birko.VersionControl.Git.Tools"),
                ("git_commit", "Birko.VersionControl.Git.Tools"), ("git_merge", "Birko.VersionControl.Git.Tools"),
            });
    }

    [Fact]
    public async Task A_merge_through_git_merge_records_the_feature_in_the_changelog_and_says_so()
    {
        Seed();
        var (sentinel, merged) = Sentinel();
        var tool = sentinel.Tools.Single(t => t.Name == "git_merge");

        var reply = await tool.ExecuteAsync(_dir, new Dictionary<string, object>
        {
            ["project_name"] = "Shop", ["branch_name"] = "feature/f1-login",
        });

        reply.Should().Contain("Recorded in the project's CHANGELOG.");
        merged.Should().Equal(("Shop", "feature/f1-login"));
        Git(Repo, "log", "--format=%s", "main").Should().Contain("Add login");
    }

    [Fact]
    public async Task An_unknown_project_is_refused_without_touching_any_repository()
    {
        var (sentinel, merged) = Sentinel();

        var reply = await sentinel.Tools.Single(t => t.Name == "git_status")
            .ExecuteAsync(_dir, new Dictionary<string, object> { ["project_name"] = "Elsewhere", ["action"] = "status" });

        reply.Should().NotContain("main", "no repository was read");
        merged.Should().BeEmpty();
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
}
