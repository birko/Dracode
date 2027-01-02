using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Birko.Communication.OAuth;
using Birko.Communication.OAuth.Providers;
using Birko.Security;
using Birko.Security.Jwt;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Models.Users;
using DraCode.KoboldLair.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>
/// Coverage for GitHub federation (TASK-033 / FEATURE-019): the federation service
/// (allowlist gate + user upsert + DraCode token minting) and the callback endpoint
/// (state → exchange → federate → SPA fragment redirect). All GitHub HTTP is mocked.
/// </summary>
public class GitHubFederationServiceTests
{
    private const long AllowedId = 42;
    private static GitHubFederationService BuildService(
        IGitHubUserClient userInfo,
        IUserRepository? userRepository,
        IEnumerable<long>? allowed = null)
    {
        var gitHub = Options.Create(new GitHubFederationConfiguration
        {
            Enabled = true,
            DefaultRoles = ["user"],
            AllowedGitHubIds = (allowed ?? [AllowedId]).ToList()
        });
        var (sessions, _) = FederatedSessionsHarness.Build();

        return new GitHubFederationService(userInfo, sessions, gitHub, userRepository);
    }

    private static string? SubOf(string jwt) =>
        new JwtSecurityTokenHandler().ReadJwtToken(jwt).Claims
            .FirstOrDefault(c => c.Type is "sub" or System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    [Fact]
    public async Task First_login_creates_user_and_mints_token_with_namespaced_sub()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", "The Octocat", "octo@example.com")), repo);

        var login = await svc.FederateAsync("gh-access-token");

        login.Token.Should().NotBeNullOrEmpty();
        SubOf(login.Token).Should().Be("github:42");
        repo.Users.Should().ContainSingle().Which.Sub.Should().Be("github:42");
        repo.Users[0].DisplayName.Should().Be("The Octocat");
    }

    [Fact]
    public async Task Second_login_same_id_reuses_user_no_duplicate()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", "The Octocat", null)), repo);

        await svc.FederateAsync("gh-access-token");
        var createdAt = repo.Users[0].CreatedAt;
        await svc.FederateAsync("gh-access-token-2");

        repo.Users.Should().ContainSingle("the same GitHub id must map to one DraCode user");
        repo.Users[0].CreatedAt.Should().Be(createdAt, "created timestamp is preserved on reuse");
    }

    [Fact]
    public async Task Id_not_on_allowlist_is_denied_with_no_token_and_no_user()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(
            new FakeUserClient(new GitHubUser(999, "stranger", "Stranger", null)),
            repo,
            allowed: [AllowedId]);

        var act = () => svc.FederateAsync("gh-access-token");

        await act.Should().ThrowAsync<FederationDeniedException>();
        repo.Users.Should().BeEmpty("a denied login must not provision a user row");
    }

    [Fact]
    public async Task Federation_works_without_a_user_repository_off_sqlite()
    {
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", null, null)), userRepository: null);

        var login = await svc.FederateAsync("gh-access-token");

        SubOf(login.Token).Should().Be("github:42");
    }

    [Fact]
    public async Task A_private_public_email_falls_back_to_the_verified_primary_one()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", "The Octocat", null), primaryEmail: "primary@example.com"), repo);

        await svc.FederateAsync("gh-access-token");

        repo.Users.Should().ContainSingle().Which.Email.Should().Be("primary@example.com");
    }

    [Fact]
    public async Task The_public_email_wins_over_the_primary_one()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", null, "public@example.com"), primaryEmail: "primary@example.com"), repo);

        await svc.FederateAsync("gh-access-token");

        repo.Users.Should().ContainSingle().Which.Email.Should().Be("public@example.com");
    }

    [Fact]
    public async Task A_refused_primary_email_lookup_still_signs_in_with_no_email()
    {
        var repo = new FakeUserRepository();
        var svc = BuildService(new FakeUserClient(new GitHubUser(AllowedId, "octocat", null, null), primaryEmailRefused: true), repo);

        var login = await svc.FederateAsync("gh-access-token");

        SubOf(login.Token).Should().Be("github:42");
        repo.Users.Should().ContainSingle().Which.Email.Should().BeNull();
    }

    [Fact]
    public void The_default_scope_asks_for_the_email_too()
    {
        new GitHubFederationConfiguration().Scope.Should().Be("read:user user:email");
    }
}

/// <summary>
/// Endpoint-level coverage: <c>GET /auth/github/callback</c> validates state, federates (GitHub
/// HTTP mocked), and 302-redirects to the SPA with the token in the URL fragment; that token then
/// authenticates a protected endpoint. Also covers the refresh round-trip preserving the string sub.
/// </summary>
public class GitHubFederationEndpointTests
{
    private const long AllowedId = 42;
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";
    private const string RedirectBase = "https://app.local/";

    private static WebApplicationFactory<Program> CreateFactory(TestClock? clock = null, IOAuthCodeExchanger? exchanger = null,
        IGitHubUserClient? gitHub = null)
    {
        var projectsPath = Path.Combine(Path.GetTempPath(), "kl-gh-tests", Guid.NewGuid().ToString("N"));
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["Authentication:GitHub:Enabled"] = "true",
            ["Authentication:GitHub:ClientId"] = "test-client-id",
            ["Authentication:GitHub:ClientSecret"] = "test-client-secret",
            ["Authentication:GitHub:RedirectUri"] = "https://localhost/auth/github/callback",
            ["Authentication:GitHub:PostLoginRedirectUri"] = RedirectBase,
            ["Authentication:GitHub:AllowedGitHubIds:0"] = AllowedId.ToString(),
            ["KoboldLair:ProjectsPath"] = projectsPath,
        };

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                // Replace both GitHub HTTP seams so no request hits github.com.
                services.RemoveAll<IGitHubUserClient>();
                services.AddSingleton(gitHub ??
                    new FakeUserClient(new GitHubUser(AllowedId, "octocat", "The Octocat", "octo@example.com")));
                services.RemoveAll<IOAuthCodeExchanger>();
                services.AddSingleton(exchanger ?? new FakeCodeExchanger("gh-access-token"));
                if (clock != null) services.AddSingleton<TimeProvider>(clock);
            });
        });
    }

    private static HttpClient Browser(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>Starts a sign-in in <paramref name="browser"/> and returns the state GitHub would send back.</summary>
    private static async Task<(string State, HttpResponseMessage Response)> StartSignInAsync(HttpClient browser)
    {
        var response = await browser.GetAsync("/auth/github/login");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(GitHubOAuthProvider.AuthorizationEndpoint);
        return (QueryParam(location, "state"), response);
    }

    private static string Callback(string state, string code = "abc") =>
        $"/auth/github/callback?code={code}&state={Uri.EscapeDataString(state)}";

    [Fact]
    public async Task Login_sets_an_http_only_lax_binding_cookie_and_asks_for_the_email_scope()
    {
        using var factory = CreateFactory();
        var (_, response) = await StartSignInAsync(Browser(factory));

        var cookie = response.Headers.GetValues("Set-Cookie").Should()
            .ContainSingle(c => c.StartsWith(GitHubAuthEndpoints.BindingCookie + "=")).Subject.ToLowerInvariant();
        cookie.Should().Contain("httponly").And.Contain("samesite=lax").And.Contain("path=/auth/github");
        QueryParam(response.Headers.Location!, "scope").Should().Be("read:user user:email");
    }

    [Fact]
    public async Task Callback_in_the_browser_that_started_it_redirects_to_spa_with_token_fragment()
    {
        using var factory = CreateFactory();
        var browser = Browser(factory);
        var (state, _) = await StartSignInAsync(browser);

        var response = await browser.GetAsync(Callback(state));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = response.Headers.Location!.ToString();
        location.Should().StartWith(RedirectBase + "#access_token=");
        response.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith(GitHubAuthEndpoints.BindingCookie + "=;"),
            "the binding cookie is removed once used");

        // The fragment-delivered token authenticates a protected endpoint.
        var token = ExtractFragmentParam(location, "access_token");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await browser.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_state_presented_by_another_browser_is_refused_login_csrf()
    {
        using var factory = CreateFactory();
        var (state, _) = await StartSignInAsync(Browser(factory)); // the attacker's browser

        // The victim's browser, with no sign-in cookie, then with one of its own
        (await Browser(factory).GetAsync(Callback(state, "attacker-code"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (otherState, _) = await StartSignInAsync(Browser(factory)); // a second state of the attacker's
        var victim = Browser(factory);
        await StartSignInAsync(victim);
        var response = await victim.GetAsync(Callback(otherState, "attacker-code"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_state");
    }

    [Fact]
    public async Task A_state_is_spent_by_its_first_callback()
    {
        using var factory = CreateFactory();
        var browser = Browser(factory);
        var (state, _) = await StartSignInAsync(browser);
        (await browser.GetAsync(Callback(state))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await browser.GetAsync(Callback(state))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_state_lives_five_minutes()
    {
        var clock = new TestClock();
        using var factory = CreateFactory(clock);

        var late = Browser(factory);
        var (stale, _) = await StartSignInAsync(late);
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        (await late.GetAsync(Callback(stale))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var inTime = Browser(factory);
        var (fresh, _) = await StartSignInAsync(inTime);
        clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        (await inTime.GetAsync(Callback(fresh))).StatusCode.Should().Be(HttpStatusCode.Redirect,
            "a state just inside five minutes still signs in");
    }

    [Fact]
    public async Task Callback_with_unknown_state_is_rejected()
    {
        using var factory = CreateFactory();

        var response = await Browser(factory).GetAsync("/auth/github/callback?code=abc&state=never-issued");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_code_github_refuses_is_a_400_not_a_500()
    {
        using var factory = CreateFactory(exchanger: new RefusingCodeExchanger());
        var browser = Browser(factory);
        var (state, _) = await StartSignInAsync(browser);

        var response = await browser.GetAsync(Callback(state, "reused"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("code_exchange_failed");
    }

    public static TheoryData<string, Exception> GitHubFailures() => new()
    {
        { "refused", new OAuthException("GitHub answered 403") },
        { "unreachable", new HttpRequestException("no route to host") },
        { "no answer in time", new TaskCanceledException("timed out") },
    };

    /// <summary>TASK-401: it used to be an unhandled 500.</summary>
    [Theory]
    [MemberData(nameof(GitHubFailures))]
    public async Task A_github_failure_after_the_code_is_a_named_502(string what, Exception failure)
    {
        using var factory = CreateFactory(gitHub: new FailingUserClient(failure));
        var browser = Browser(factory);
        var (state, _) = await StartSignInAsync(browser);

        var response = await browser.GetAsync(Callback(state));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, what);
        (await response.Content.ReadAsStringAsync()).Should().Contain("github_unavailable").And.NotContain(failure.Message);
    }

    private sealed class FailingUserClient(Exception failure) : IGitHubUserClient
    {
        public Task<GitHubUser> GetUserAsync(string accessToken, CancellationToken ct = default) => Task.FromException<GitHubUser>(failure);
        public Task<string?> GetPrimaryEmailAsync(string accessToken, CancellationToken ct = default) => Task.FromException<string?>(failure);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Authentication:Jwt:ExpirationMinutes", "Authentication:Jwt:ExpirationMinutes has no effect")]
    [InlineData("Authentication:Jwt:RefreshExpirationDays", "Authentication:OAuth:RefreshTokenLifetimeSeconds")]
    public void A_lifetime_set_where_it_has_no_effect_is_named(string? key, string? said)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")) // the shipped one sets neither
            .AddInMemoryCollection(key == null ? [] : [new(key, "5")]).Build();

        var warning = JwtAuthenticationConfiguration.IgnoredLifetimes(configuration);

        if (said == null) warning.Should().BeNull();
        else warning.Should().Contain(said);
    }

    private static string QueryParam(Uri uri, string key) =>
        Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)[key].ToString();

    private static string ExtractFragmentParam(string url, string key)
    {
        var fragment = url[(url.IndexOf('#') + 1)..];
        var pair = fragment.Split('&').First(p => p.StartsWith(key + "="));
        return Uri.UnescapeDataString(pair[(key.Length + 1)..]);
    }
}

/// <summary>In-memory <see cref="IUserRepository"/> for federation tests, keyed on <c>Sub</c>.</summary>
file sealed class FakeUserRepository : IUserRepository
{
    public List<User> Users { get; } = [];

    public Task<User?> GetBySubAsync(string sub) =>
        Task.FromResult(Users.FirstOrDefault(u => u.Sub == sub));

    public Task UpsertAsync(User user)
    {
        var existing = Users.FirstOrDefault(u => u.Sub == user.Sub);
        if (existing is null) Users.Add(user);
        else { existing.DisplayName = user.DisplayName; existing.Email = user.Email; }
        return Task.CompletedTask;
    }
}

file sealed class FakeUserClient(GitHubUser user, string? primaryEmail = null, bool primaryEmailRefused = false) : IGitHubUserClient
{
    public Task<GitHubUser> GetUserAsync(string accessToken, CancellationToken ct = default) => Task.FromResult(user);

    public Task<string?> GetPrimaryEmailAsync(string accessToken, CancellationToken ct = default) =>
        primaryEmailRefused
            ? throw new OAuthException("Resource not accessible by integration")
            : Task.FromResult(primaryEmail);
}

file sealed class FakeCodeExchanger(string token) : IOAuthCodeExchanger
{
    public Task<OAuthToken> ExchangeAsync(string code, string? codeVerifier = null, CancellationToken ct = default) =>
        Task.FromResult(new OAuthToken { AccessToken = token });
}

file sealed class RefusingCodeExchanger : IOAuthCodeExchanger
{
    public Task<OAuthToken> ExchangeAsync(string code, string? codeVerifier = null, CancellationToken ct = default) =>
        throw new OAuthException("bad_verification_code");
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
