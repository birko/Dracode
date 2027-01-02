using System.IdentityModel.Tokens.Jwt;
using Birko.Security;
using Birko.Security.Jwt;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.Stores;
using Birko.Time;
using DraCode.KoboldLair.Server.Auth;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>Builds <see cref="FederatedSessions"/> on the production OAuth store registration, as Program.cs does.</summary>
internal static class FederatedSessionsHarness
{
    public const string Secret = "test-secret-key-at-least-32-characters-long-xyz";

    public sealed class MutableClock : IDateTimeProvider
    {
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;
        public DateTimeOffset OffsetUtcNow => new(UtcNow);
        public DateOnly Today => DateOnly.FromDateTime(UtcNow);
    }

    /// <param name="dbPath">A SQLite file, or null for the in-memory stores.</param>
    public static (FederatedSessions sessions, IRefreshTokenStore refreshTokens) Build(
        string? dbPath = null, IDateTimeProvider? clock = null, int refreshLifetimeSeconds = 1209600,
        GitHubFederationConfiguration? gitHub = null)
    {
        var services = new ServiceCollection();
        services.AddKoboldLairOAuthStores(dbPath != null
            ? DraCode.KoboldLair.Data.DataStores.SqLite(dbPath)
            : DraCode.KoboldLair.Data.DataStores.Create("InMemory", ""));
        var sp = services.BuildServiceProvider();

        var tokenOptions = new TokenOptions { Secret = Secret, Issuer = "KoboldLair", Audience = "KoboldLair" };
        var server = new OAuthServer(
            new OAuthServerSettings
            {
                Issuer = "KoboldLair",
                AccessTokenLifetimeSeconds = 3600,
                RefreshTokenLifetimeSeconds = refreshLifetimeSeconds,
                RotateRefreshTokens = true
            },
            new JwtTokenProvider(tokenOptions), tokenOptions,
            sp.GetRequiredService<IOAuthClientStore>(),
            sp.GetRequiredService<IAuthorizationCodeStore>(),
            sp.GetRequiredService<IRefreshTokenStore>(),
            sp.GetRequiredService<IDeviceCodeStore>(),
            sp.GetRequiredService<IConsentStore>(),
            deviceVerificationUri: "https://localhost/device",
            clock: clock ?? new SystemDateTimeProvider());
        var refreshTokens = sp.GetRequiredService<IRefreshTokenStore>();
        gitHub ??= new GitHubFederationConfiguration { Enabled = true, AllowedGitHubIds = [42] };
        return (new FederatedSessions(server, sp.GetRequiredService<IOAuthClientStore>(), refreshTokens,
            Microsoft.Extensions.Options.Options.Create(gitHub)), refreshTokens);
    }
}

/// <summary>
/// TASK-108: GitHub sign-in sessions live on the Birko OAuth server — they survive a restart, rotate on refresh, revoke
/// the family on reuse, expire, and end on logout.
/// </summary>
public class FederatedSessionsTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"dracode_sessions_test_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch { }
    }

    private static IReadOnlyDictionary<string, string> ClaimsOf(string jwt) =>
        new JwtSecurityTokenHandler().ReadJwtToken(jwt).Claims
            .GroupBy(c => c.Type).ToDictionary(g => g.Key, g => g.First().Value);

    [Fact]
    public async Task A_refresh_token_issued_before_a_restart_still_renews_after_it()
    {
        var (beforeRestart, _) = FederatedSessionsHarness.Build(_dbPath);
        var login = await beforeRestart.IssueAsync("github:42", "The Octocat", ["user"], "octo@example.com");

        var (afterRestart, _) = FederatedSessionsHarness.Build(_dbPath);
        var renewed = await afterRestart.RefreshAsync(login.RefreshToken);

        renewed.Should().NotBeNull();
        var claims = ClaimsOf(renewed!.Token);
        claims["sub"].Should().Be("github:42");
        claims["name"].Should().Be("The Octocat");
        claims["email"].Should().Be("octo@example.com");
        claims["scope"].Split(' ').Should().BeEquivalentTo(
            KoboldLairPermissionChecker.ExpandRolesToPermissions(["user"]));
        renewed.Roles.Should().Equal("user");
        renewed.Username.Should().Be("The Octocat");
    }

    [Fact]
    public async Task Refresh_rotates_and_a_reused_token_revokes_the_whole_family()
    {
        var (sessions, _) = FederatedSessionsHarness.Build(_dbPath);
        var login = await sessions.IssueAsync("github:42", "octocat", ["user"], null);

        var first = await sessions.RefreshAsync(login.RefreshToken);
        first.Should().NotBeNull();
        first!.RefreshToken.Should().NotBe(login.RefreshToken);

        (await sessions.RefreshAsync(login.RefreshToken)).Should().BeNull("a used refresh token is revoked");
        (await sessions.RefreshAsync(first.RefreshToken)).Should().BeNull("reuse revokes every token of the family");
    }

    [Fact]
    public async Task A_person_taken_off_the_allowlist_is_signed_out_of_every_session()
    {
        var gitHub = new GitHubFederationConfiguration { Enabled = true, AllowedGitHubIds = [42, 43] };
        var (sessions, _) = FederatedSessionsHarness.Build(_dbPath, gitHub: gitHub);
        var laptop = await sessions.IssueAsync("github:42", "octocat", ["user"], null);
        var phone = await sessions.IssueAsync("github:42", "octocat", ["user"], null);
        var other = await sessions.IssueAsync("github:43", "hubot", ["user"], null);

        gitHub.AllowedGitHubIds.Remove(42);

        (await sessions.RefreshAsync(laptop.RefreshToken)).Should().BeNull();
        gitHub.AllowedGitHubIds.Add(42);
        (await sessions.RefreshAsync(phone.RefreshToken)).Should().BeNull("their other sessions ended too");
        (await sessions.RefreshAsync(other.RefreshToken)).Should().NotBeNull();
    }

    [Theory]
    [InlineData("github:7")]
    [InlineData("github:+42")]
    [InlineData("someone")]
    public async Task Only_an_allowed_GitHub_id_renews(string sub)
    {
        var (sessions, _) = FederatedSessionsHarness.Build();
        var login = await sessions.IssueAsync(sub, "x", ["user"], null);

        (await sessions.RefreshAsync(login.RefreshToken)).Should().BeNull();
    }

    [Fact]
    public async Task With_GitHub_sign_in_off_no_session_renews()
    {
        var (sessions, _) = FederatedSessionsHarness.Build(gitHub: new() { Enabled = false, AllowedGitHubIds = [42] });
        var login = await sessions.IssueAsync("github:42", "octocat", ["user"], null);

        (await sessions.RefreshAsync(login.RefreshToken)).Should().BeNull();
    }

    [Fact]
    public async Task A_renewal_carries_todays_roles_and_goes_on_renewing()
    {
        var gitHub = new GitHubFederationConfiguration { Enabled = true, AllowedGitHubIds = [42], DefaultRoles = ["admin"] };
        var (sessions, _) = FederatedSessionsHarness.Build(_dbPath, gitHub: gitHub);
        var login = await sessions.IssueAsync("github:42", "The Octocat", ["admin"], "octo@example.com");
        gitHub.DefaultRoles = ["viewer"];

        var renewed = await sessions.RefreshAsync(login.RefreshToken);

        renewed!.Roles.Should().Equal("viewer");
        var claims = ClaimsOf(renewed.Token);
        claims["scope"].Split(' ', ',').Should().BeEquivalentTo(KoboldLairPermissionChecker.ViewAll, KoboldLairPermissionChecker.ViewOwn);
        claims["name"].Should().Be("The Octocat");
        claims["email"].Should().Be("octo@example.com");
        (await sessions.RefreshAsync(renewed.RefreshToken))!.Roles.Should().Equal("viewer");
        (await sessions.RefreshAsync(login.RefreshToken)).Should().BeNull("a used refresh token is still revoked");
    }

    [Theory]
    [InlineData(null, "user")]
    [InlineData("viewer", "viewer")]
    [InlineData("admin", "admin")]
    public void The_configured_roles_replace_the_built_in_one(string? configured, string expected)
    {
        var settings = new Dictionary<string, string?> { ["Enabled"] = "true" };
        if (configured != null) settings["DefaultRoles:0"] = configured;

        var gitHub = new ConfigurationBuilder().AddInMemoryCollection(settings).Build().Get<GitHubFederationConfiguration>()!;

        gitHub.Roles().Should().Equal(expected);
    }

    [Fact]
    public async Task An_expired_refresh_token_no_longer_renews()
    {
        var clock = new FederatedSessionsHarness.MutableClock();
        var (sessions, _) = FederatedSessionsHarness.Build(_dbPath, clock, refreshLifetimeSeconds: 60);
        var login = await sessions.IssueAsync("github:42", "octocat", ["user"], null);

        clock.UtcNow = clock.UtcNow.AddSeconds(61);

        (await sessions.RefreshAsync(login.RefreshToken)).Should().BeNull();
    }

    [Fact]
    public async Task Logout_ends_the_session_and_leaves_other_devices_signed_in()
    {
        var (sessions, _) = FederatedSessionsHarness.Build(_dbPath);
        var phone = await sessions.IssueAsync("github:42", "octocat", ["user"], null);
        var laptop = await sessions.IssueAsync("github:42", "octocat", ["user"], null);

        await sessions.RevokeAsync(phone.RefreshToken);

        // Another tab of the phone still holds the token and renews with it (TASK-401): refused, and nothing else ends
        (await sessions.RefreshAsync(phone.RefreshToken)).Should().BeNull();
        (await sessions.RefreshAsync(laptop.RefreshToken)).Should().NotBeNull();
        await sessions.RevokeAsync(phone.RefreshToken); // signing out again does nothing
    }

    [Fact]
    public async Task The_local_hash_matches_the_record_the_server_stored()
    {
        // A renewal reads whose token it is by hashing it itself; this pins that format.
        var (sessions, refreshTokens) = FederatedSessionsHarness.Build();
        var login = await sessions.IssueAsync("github:42", "octocat", ["user"], null);

        var record = await refreshTokens.GetByHashAsync(FederatedSessions.HashRefreshToken(login.RefreshToken));

        record.Should().NotBeNull();
        record!.UserId.Should().Be("github:42");
        record.ClientId.Should().Be(FederatedSessions.ClientId);
    }

    [Fact]
    public async Task Roles_that_grant_no_permission_are_refused()
    {
        // An empty scope would be widened to everything the client allows.
        var (sessions, _) = FederatedSessionsHarness.Build();

        var act = () => sessions.IssueAsync("github:42", "octocat", ["no-such-role"], null);

        await act.Should().ThrowAsync<FederationDeniedException>();
    }
}
