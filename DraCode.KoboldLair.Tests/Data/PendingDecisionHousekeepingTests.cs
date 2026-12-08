using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DraCode.KoboldLair.Tests.Data;

/// <summary>
/// The <c>pending_decisions</c> table stays cheap (TASK-167):
/// <list type="bullet">
/// <item>its four lookups have indexes, created on an existing table too;</item>
/// <item>a decision over 256 KB is refused rather than stored;</item>
/// <item>a project's decisions go with the project.</item>
/// </list>
/// Resolved decisions are kept while their project lives: Kobolds hear a task's past answers on every run, and dependent
/// tasks inherit them.
/// </summary>
public class PendingDecisionHousekeepingTests : IAsyncLifetime
{
    private string _dir = null!;
    private string _db = null!;
    private SqlPendingDecisionRepository _repo = null!;

    public async Task InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"dracode_decisions_hk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "koboldlair.db");
        _repo = new SqlPendingDecisionRepository(_db);
        await _repo.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private static PendingDecision Decision(string project, string task = "t-1", string question = "Which database?") => new()
    {
        ProjectId = project, TaskId = task, Source = PendingDecisionSource.AskHuman,
        Question = new AskHumanQuestion(question, ["SQLite", "Postgres"], false, "ctx").ToJson()
    };

    private IReadOnlyList<string> Indexes()
    {
        using var connection = new SqliteConnection($"Data Source={_db}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'pending_decisions'";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public void The_four_lookups_have_indexes()
    {
        Indexes().Should().Contain(SqlPendingDecisionRepository.IndexNames);
        SqlPendingDecisionRepository.IndexNames.Should().HaveCount(4);
    }

    [Fact]
    public async Task An_existing_table_without_the_indexes_gets_them_on_the_next_start()
    {
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={_db}"))
        {
            connection.Open();
            foreach (var name in SqlPendingDecisionRepository.IndexNames)
            {
                using var drop = connection.CreateCommand();
                drop.CommandText = $"DROP INDEX IF EXISTS \"{name}\"";
                drop.ExecuteNonQuery();
            }
        }
        Indexes().Should().NotContain(SqlPendingDecisionRepository.IndexNames);

        await new SqlPendingDecisionRepository(_db).InitializeAsync();

        Indexes().Should().Contain(SqlPendingDecisionRepository.IndexNames);
    }

    [Fact]
    public async Task A_decision_over_256_KB_is_refused_and_nothing_is_stored()
    {
        var big = Decision("p-1", question: new string('x', SqlPendingDecisionRepository.MaxPayloadBytes));

        var create = () => _repo.CreateAsync(big);

        await create.Should().ThrowAsync<DecisionTooLargeException>().WithMessage("*256 KB*");
        (await _repo.GetUnresolvedForProjectAsync("p-1")).Should().BeEmpty();
    }

    [Fact]
    public async Task The_escalation_counts_toward_the_limit()
    {
        var decision = Decision("p-1");
        decision.Source = PendingDecisionSource.Escalation;
        decision.Escalation = new Birko.AI.Orchestration.Models.EscalationAlert
        {
            Summary = new string('y', SqlPendingDecisionRepository.MaxPayloadBytes)
        };

        var create = () => _repo.CreateAsync(decision);

        await create.Should().ThrowAsync<DecisionTooLargeException>();
    }

    [Fact]
    public async Task A_decision_just_under_the_limit_is_stored()
    {
        var question = new string('x', SqlPendingDecisionRepository.MaxPayloadBytes - 1000);

        await _repo.CreateAsync(Decision("p-1", question: question));

        (await _repo.GetUnresolvedForProjectAsync("p-1")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_projects_decisions_go_with_it_and_no_other_projects()
    {
        var open = Decision("p-1");
        var answered = Decision("p-1", "t-2");
        var other = Decision("p-2");
        foreach (var d in new[] { open, answered, other })
            await _repo.CreateAsync(d);
        await _repo.ResolveAsync(answered.Id, PendingDecisionResolution.Answered, "Postgres", DateTime.UtcNow);

        (await _repo.DeleteForProjectAsync("p-1")).Should().Be(2);

        (await _repo.GetByIdAsync(open.Id)).Should().BeNull();
        (await _repo.GetByIdAsync(answered.Id)).Should().BeNull();
        (await _repo.GetByIdAsync(other.Id)).Should().NotBeNull();
    }
}
