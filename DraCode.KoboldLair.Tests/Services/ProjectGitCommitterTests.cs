using System.Diagnostics;
using Birko.VersionControl.Git;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// The server commits as KoboldLair (TASK-270): a server user with no git configuration failed every commit with
/// "Committer identity unknown". The identity applies even over a configured one (the person's choice); the author
/// stays the Kobold named for the commit.
/// </summary>
public class ProjectGitCommitterTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), $"dracode_committer_{Guid.NewGuid():N}");

    public ProjectGitCommitterTests() => Directory.CreateDirectory(_repo);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_repo, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ServerOptions_NameKoboldLairAsCommitter()
    {
        var options = ProjectGit.ServerOptions();

        options.CommitterName.Should().Be("KoboldLair");
        options.CommitterEmail.Should().Be("koboldlair@koboldlair.local");
        options.DefaultBranch.Should().Be("main");
        options.MergeWithLocalChanges.Should().BeTrue();
    }

    [Fact]
    public async Task Commit_HasKoboldLairAsCommitter_AndTheKoboldAsAuthor_OverTheRepositorysOwnIdentity()
    {
        var git = new GitService(ProjectGit.ServerOptions());
        (await git.InitRepositoryAsync(_repo)).Should().BeTrue("the test needs git");
        Git("config", "user.name", "Someone Else");
        Git("config", "user.email", "someone@example.com");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "a");
        await git.StageAsync(_repo, new[] { "a.txt" });

        (await git.CommitChangesAsync(_repo, "feat: a", "Kobold-coding")).Should().Be(CommitResult.Committed);

        Git("log", "-1", "--format=%an <%ae>|%cn <%ce>").Trim().Should()
            .Be("Kobold-coding <kobold-coding@koboldlair.local>|KoboldLair <koboldlair@koboldlair.local>");
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, $"git {string.Join(' ', args)} should succeed");
        return output;
    }
}
