using Birko.AI.Resilience.Configuration;
using Birko.AI.Resilience.Services;
using Birko.AI.Resilience.Stores;
using DraCode.KoboldLair.Agents.Tools;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace DraCode.KoboldLair.Tests.Agents;

/// <summary>
/// What <c>view_cost_report</c> says of budgets, rate limits and large totals (TASK-399): every budget set with its spend,
/// rate limits named as off when they are, and token totals past an int's range.
/// </summary>
public class CostReportFiguresTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"kl-cost-{Guid.NewGuid():N}");
    private readonly KoboldLairConfiguration _config = new();
    private readonly List<Project> _projects = [new() { Id = "p-1", Name = "menu" }, new() { Id = "p-2", Name = "billing" }, new() { Id = "p-3", Name = "blog" }];
    private readonly IUsageRepository _usage;

    public CostReportFiguresTests()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture; // $1.0000, whatever the machine
        Directory.CreateDirectory(_dir);
        _usage = ResilienceStores.UsageAsync(DataStores.SqLite(Path.Combine(_dir, "koboldlair.db"))).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private BudgetConfiguration Budget => _config.CostTracking.Budget;

    private Task Spend(string project, double cost, string provider = "lan2", int tokens = 100, DateTime? at = null) =>
        _usage.RecordUsageAsync(new UsageRecordEntity
        {
            ProjectId = project, Provider = provider, Model = "m", TotalTokens = tokens, EstimatedCostUsd = cost,
            RecordedAt = at ?? DateTime.UtcNow,
        });

    private Task<string> Report(string action, bool admin = true) =>
        new ViewCostReportTool(new CostTrackingService(_config.CostTracking, NullLogger<CostTrackingService>.Instance, _usage),
                new CallerProjects(() => _projects, () => admin), _config, _usage, new ProviderRateLimiter(_config.RateLimiting))
            .ExecuteAsync(_dir, new Dictionary<string, object> { ["action"] = action });

    [Fact]
    public async Task A_budget_far_from_its_limit_is_reported_with_its_spend()
    {
        Budget.DailyBudgetUsd = 10;
        await Spend("p-1", 1);
        await Spend("p-1", 5, at: DateTime.UtcNow.Date.AddDays(-1)); // not today's

        var report = await Report("budget");

        report.Should().NotContain("No budget").And.Contain("| Today | OK | $1.0000 | $10.00 | $9.0000 |");
        report.Should().NotContain("This month", "no monthly budget is set").And.NotContain("roject");
    }

    [Fact]
    public async Task Every_budget_set_is_reported_with_a_state_of_its_own()
    {
        Budget.DailyBudgetUsd = 5;
        Budget.MonthlyBudgetUsd = 6;
        Budget.ProjectBudgetUsd = 4;
        Budget.TaskBudgetUsd = 0.5;
        await Spend("p-1", 1.5);
        await Spend("p-2", 3.5);
        await Spend("p-1", 50, at: new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-1));

        var report = await Report("budget");

        report.Should().Contain("| Today | EXCEEDED | $5.0000 | $5.00 | $0.0000 |");
        report.Should().Contain("| This month | Warning | $5.0000 | $6.00 | $1.0000 |", "last month's spend is not this month's");
        report.Should().Contain("| Project menu | EXCEEDED | $51.5000 |", "a project's budget is for its whole life");
        report.Should().Contain("| Project billing | Warning | $3.5000 |");
        report.Should().Contain("never enforced");
    }

    [Fact]
    public async Task Of_the_projects_far_from_their_budget_only_the_largest_spender_is_named()
    {
        Budget.ProjectBudgetUsd = 100;
        (await Report("budget")).Should().Contain("| Each project | OK | $0.0000 | $100.00 |");
        await Spend("p-1", 1);
        await Spend("p-2", 2);

        (await Report("budget")).Should().Contain("| Project billing | OK | $2.0000 |").And.NotContain("menu");
    }

    [Fact]
    public async Task No_budget_set_says_so_and_cost_tracking_switched_off_is_named()
    {
        (await Report("budget")).Should().Contain("No budget limits configured");

        Budget.MonthlyBudgetUsd = 6;
        (await Report("budget")).Should().Contain("| This month | OK |").And.NotContain("Cost tracking is off");
        _config.CostTracking.Enabled = false;
        (await Report("budget")).Should().Contain("Cost tracking is off");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rate_limits_say_whether_they_are_enforced(bool enabled)
    {
        _config.RateLimiting.Enabled = enabled;
        (await Report("rate_limits")).Should().Be(enabled ? "No rate limit configurations found." : "Rate limiting is not enabled.");

        _config.RateLimiting.ProviderLimits.Add(new ProviderRateLimit { Provider = "openai", RequestsPerMinute = 60 });
        var report = await Report("rate_limits");

        report.Should().Contain("- RPM: 0/60");
        report.Contains("Rate limiting is off").Should().Be(!enabled);
    }

    /// <summary>
    /// TASK-413: the check runs before every model call, and failed with an overflow once one window's tokens passed an
    /// int's range (Birko TASK-1186).
    /// </summary>
    [Fact]
    public async Task A_budget_is_checked_past_an_ints_range_of_tokens()
    {
        (Budget.DailyBudgetUsd, Budget.MonthlyBudgetUsd, Budget.ProjectBudgetUsd) = (10, 10, 3);
        await Spend("p-1", 1, tokens: 1_500_000_000);
        await Spend("p-1", 1, tokens: 1_500_000_000);
        var costs = new CostTrackingService(_config.CostTracking, NullLogger<CostTrackingService>.Instance, _usage);

        (await costs.CheckBudgetAsync("p-1")).IsWithinBudget.Should().BeTrue();
        await Spend("p-1", 1);
        (await costs.CheckBudgetAsync("p-1")).Should().Match<BudgetStatus>(s => !s.IsWithinBudget && s.BudgetType == "project");

        (await Report("budget")).Should().Contain("| Today | OK | $3.0000 |").And.Contain("| Project menu | EXCEEDED |");
        (await Report("summary")).Should().Contain($"| lan2 | 3 | {3_000_000_100:N0} |");
    }

    [Theory]
    [InlineData("summary", true)]
    [InlineData("daily", true)]
    [InlineData("daily", false)]
    public async Task Token_totals_past_an_ints_range_are_added_up(string action, bool admin)
    {
        await Spend("p-1", 1, "lan2", 1_500_000_000);
        await Spend("p-2", 1, "openai", 1_500_000_000);

        (await Report(action, admin)).Should().Contain($"{3_000_000_000:N0}");
    }
}
