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

    /// <summary>TASK-405: the commit of named files took along whatever else was staged.</summary>
    [Fact]
    public async Task Committing_named_files_leaves_what_else_is_staged_out_of_the_commit_and_staged()
    {
        var git = new GitService(ProjectGit.ServerOptions());
        (await git.InitRepositoryAsync(_repo)).Should().BeTrue("the test needs git");
        var docs = Directory.CreateDirectory(Path.Combine(_repo, "docs")).FullName;
        File.WriteAllText(Path.Combine(_repo, "theirs.txt"), "a person's");
        File.WriteAllText(Path.Combine(docs, "README1.md"), "theirs, and what README[1].md matches as a pattern");
        Git("add", "theirs.txt", "docs/README1.md");
        File.WriteAllText(Path.Combine(docs, "README[1].md"), "ours");

        (await git.CommitFilesAsync(docs, "docs: ours", ["README[1].md"])).Should().Be(CommitResult.Committed, "also as the first commit, and from a subfolder");

        Git("show", "--name-only", "--format=%an|%cn", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().Equal("KoboldLair|KoboldLair", "docs/README[1].md");
        Git("diff", "--cached", "--name-only").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Should().Equal(["docs/README1.md", "theirs.txt"], "it is still staged for the person's own commit");
        (await git.CommitFilesAsync(docs, "docs: again", ["README[1].md"])).Should().Be(CommitResult.NoChanges);
    }

    [Fact]
    public async Task Committing_named_files_with_nothing_else_staged_commits_them()
    {
        var git = new GitService(ProjectGit.ServerOptions());
        (await git.InitRepositoryAsync(_repo)).Should().BeTrue("the test needs git");
        File.WriteAllText(Path.Combine(_repo, "ours.md"), "ours");
        File.WriteAllText(Path.Combine(_repo, "untracked.txt"), "x");

        (await git.CommitFilesAsync(_repo, "docs: ours", ["ours.md"])).Should().Be(CommitResult.Committed);

        Git("show", "--name-only", "--format=", "HEAD").Trim().Should().Be("ours.md");
        (await git.CommitFilesAsync(_repo, "docs: again", ["ours.md"])).Should().Be(CommitResult.NoChanges);
    }

    /// <summary>TASK-405: a branch merged into the base was kept when another branch was checked out.</summary>
    [Fact]
    public async Task A_branch_merged_into_the_base_is_deleted_whatever_is_checked_out_and_an_unmerged_one_is_not()
    {
        var git = new GitService(ProjectGit.ServerOptions());
        (await git.InitRepositoryAsync(_repo)).Should().BeTrue("the test needs git");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a");
        await git.StageAllAsync(_repo);
        await git.CommitChangesAsync(_repo, "a");
        Git("branch", "develop");
        foreach (var name in new[] { "merged", "open" })
        {
            Git("checkout", "-q", "-b", "feature/" + name, "main");
            File.WriteAllText(Path.Combine(_repo, name + ".txt"), name);
            await git.StageAllAsync(_repo);
            await git.CommitChangesAsync(_repo, name);
        }
        Git("checkout", "-q", "develop");
        await git.MergeAsync(_repo, "feature/merged", "main");

        (await git.TryDeleteMergedBranchAsync(_repo, "feature/merged", "main")).Should().BeTrue();
        (await git.TryDeleteMergedBranchAsync(_repo, "feature/open", "main")).Should().BeFalse("its work is nowhere else");
        Git("branch", "--list", "feature/*").Trim().Should().Be("feature/open");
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
