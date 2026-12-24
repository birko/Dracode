using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.Endpoints.Authorize;
using DraCode.KoboldLair.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>
/// Signing a device or an app in over the server's own routes: a device's token carries at most what the person who
/// approved it holds, and an approved code is exchanged once (TASK-348); an app's token from <c>/authorize</c> carries at
/// most what the signed-in user holds (TASK-362).
/// </summary>
public class DeviceApprovalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kl-device", Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;

    public DeviceApprovalTests()
    {
        Directory.CreateDirectory(_dir);
        var db = Path.Combine(_dir, "koboldlair.db");
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = "test-secret-key-at-least-32-characters-long-xyz",
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["Authentication:OAuth:Enabled"] = "true",
            ["Authentication:OAuth:AllowDynamicRegistration"] = "true",
            // The approver, github:1, may sign in; what a person approved renews only while they may (TASK-366)
            ["Authentication:GitHub:Enabled"] = "true",
            ["Authentication:GitHub:AllowedGitHubIds:0"] = "1",
            ["Authentication:GitHub:DefaultRoles:0"] = "admin",
            ["KoboldLair:ProjectsPath"] = _dir,
            ["KoboldLair:Data:SqLitePath"] = db,
        };
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddKoboldLairOAuthStores(DraCode.KoboldLair.Data.DataStores.SqLite(db));
            });
        });
        _client = _host.CreateClient();
    }

    public void Dispose()
    {
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<HttpResponseMessage> PostAsAsync(string scope, string uri, object body)
    {
        var token = _host.Services.GetRequiredService<ITokenProvider>()
            .GenerateToken(new Dictionary<string, string> { ["sub"] = "github:1", ["scope"] = scope }).Token;
        return await _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }, Content = JsonContent.Create(body),
        });
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    /// <summary>A device client an admin allowed everything, asking for a code.</summary>
    private async Task<(string ClientId, string DeviceCode, string UserCode)> AskAsync()
    {
        var registered = await PostAsAsync("manage_users", "/register", new
        {
            name = "tv", allowedGrantTypes = new[] { "urn:ietf:params:oauth:grant-type:device_code" },
            allowedScopes = new[] { "view_own", "view_all", "manage_config" },
        });
        registered.StatusCode.Should().Be(HttpStatusCode.Created, await registered.Content.ReadAsStringAsync());
        var clientId = (await Json(registered)).GetProperty("client_id").GetString()!;
        var secret = (await Json(registered)).TryGetProperty("client_secret", out var s) ? s.GetString() : null;
        _secret = secret;
        var asked = await _client.PostAsync("/device_authorization", new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId }));
        asked.StatusCode.Should().Be(HttpStatusCode.OK, await asked.Content.ReadAsStringAsync());
        var code = await Json(asked);
        return (clientId, code.GetProperty("device_code").GetString()!, code.GetProperty("user_code").GetString()!);
    }

    private string? _secret;

    private Task<HttpResponseMessage> RedeemAsync(string clientId, string deviceCode)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = clientId, ["device_code"] = deviceCode,
        };
        if (_secret != null) form["client_secret"] = _secret;
        return _client.PostAsync("/token", new FormUrlEncodedContent(form));
    }

    [Theory]
    [InlineData("view_own,manage_projects", "view_own")]
    [InlineData("view_own view_all manage_config", "view_own view_all manage_config")]
    [InlineData("*", "view_own view_all manage_config")]
    public async Task A_device_gets_at_most_its_approvers_permissions(string approver, string granted)
    {
        var (clientId, deviceCode, userCode) = await AskAsync();

        var approved = await PostAsAsync(approver, "/device/approve", new { user_code = userCode, approved = true });
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        var redeemed = await RedeemAsync(clientId, deviceCode);

        redeemed.StatusCode.Should().Be(HttpStatusCode.OK, await redeemed.Content.ReadAsStringAsync());
        (await Json(redeemed)).GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo(granted.Split(' '));
    }

    [Fact]
    public async Task An_approver_with_none_of_the_devices_permissions_approves_nothing()
    {
        var (clientId, deviceCode, userCode) = await AskAsync();

        var approved = await PostAsAsync("execute_agents", "/device/approve", new { user_code = userCode, approved = true });

        approved.IsSuccessStatusCode.Should().BeFalse();
        (await RedeemAsync(clientId, deviceCode)).IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task An_approved_code_is_exchanged_once_and_cannot_be_approved_again()
    {
        var (clientId, deviceCode, userCode) = await AskAsync();
        (await PostAsAsync("view_own", "/device/approve", new { user_code = userCode, approved = true })).EnsureSuccessStatusCode();

        var together = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => RedeemAsync(clientId, deviceCode)));
        together.Count(r => r.IsSuccessStatusCode).Should().Be(1);

        (await PostAsAsync("view_own", "/device/approve", new { user_code = userCode, approved = true })).IsSuccessStatusCode.Should().BeFalse();
        await Task.Delay(TimeSpan.FromSeconds(5.2)); // past the polling interval, so the answer is about the code
        var again = await RedeemAsync(clientId, deviceCode);
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(again)).GetProperty("error").GetString().Should().Be("invalid_grant");
    }

    private const string Callback = "https://app/cb";

    /// <summary>An app an admin allowed everything, which the user agreed to when they held everything.</summary>
    private async Task<(string ClientId, string Secret)> AppWithWideConsentAsync()
    {
        string[] all = ["view_own", "view_all", "manage_config"];
        var registered = await PostAsAsync("manage_users", "/register", new
        {
            name = "app", clientType = 1, redirectUris = new[] { Callback },
            allowedGrantTypes = new[] { "authorization_code", "refresh_token" }, allowedScopes = all,
        });
        registered.StatusCode.Should().Be(HttpStatusCode.Created, await registered.Content.ReadAsStringAsync());
        var app = await Json(registered);
        var clientId = app.GetProperty("client_id").GetString()!;
        using var scope = _host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<OAuthServer>().Authorize.HandleConsentAsync(
            new AuthorizeRequest { ResponseType = "code", ClientId = clientId, RedirectUri = Callback }, "github:1", approved: true, userScopes: all);
        return (clientId, app.GetProperty("client_secret").GetString()!);
    }

    private Task<HttpResponseMessage> RenewAsync(string clientId, string? secret, string refreshToken)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["client_id"] = clientId, ["refresh_token"] = refreshToken };
        if (secret != null) form["client_secret"] = secret;
        return _client.PostAsync("/token", new FormUrlEncodedContent(form));
    }

    [Fact]
    public async Task What_a_person_approved_renews_with_todays_roles_and_ends_with_their_sign_in()
    {
        // TASK-366
        var gitHub = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubFederationConfiguration>>().Value;
        (gitHub.Enabled, gitHub.AllowedGitHubIds, gitHub.DefaultRoles) = (true, [1], ["admin"]);
        var (clientId, secret) = await AppWithWideConsentAsync();
        string refresh;
        using (var scope = _host.Services.CreateScope())
            refresh = (await scope.ServiceProvider.GetRequiredService<OAuthServer>().Token.IssueForSubjectAsync(
                clientId, "github:1", "view_own view_all manage_config", new Dictionary<string, string>())).RefreshToken!;

        var renewed = await RenewAsync(clientId, secret, refresh);
        renewed.StatusCode.Should().Be(HttpStatusCode.OK, await renewed.Content.ReadAsStringAsync());
        (await Json(renewed)).GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo("view_own", "view_all", "manage_config");

        gitHub.DefaultRoles = ["user"];
        renewed = await RenewAsync(clientId, secret, (await Json(renewed)).GetProperty("refresh_token").GetString()!);
        renewed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Json(renewed)).GetProperty("scope").GetString().Should().Be("view_own");

        gitHub.AllowedGitHubIds.Clear();
        var last = (await Json(renewed)).GetProperty("refresh_token").GetString()!;
        (await RenewAsync(clientId, secret, last)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        gitHub.AllowedGitHubIds.Add(1);
        (await RenewAsync(clientId, secret, last)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the session ended");
    }

    [Fact]
    public async Task The_public_token_route_does_not_renew_a_sign_in_session()
    {
        // TASK-366
        var gitHub = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubFederationConfiguration>>().Value;
        (gitHub.Enabled, gitHub.AllowedGitHubIds) = (true, [1]);
        var sessions = _host.Services.GetRequiredService<FederatedSessions>();
        var login = await sessions.IssueAsync("github:1", "x", ["user"], null);

        (await RenewAsync(FederatedSessions.ClientId, null, login.RefreshToken)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await sessions.RefreshAsync(login.RefreshToken)).Should().NotBeNull("its own route still does");
    }

    private async Task<HttpResponseMessage> AuthorizeAsAsync(string scope, string clientId)
    {
        var token = _host.Services.GetRequiredService<ITokenProvider>()
            .GenerateToken(new Dictionary<string, string> { ["sub"] = "github:1", ["scope"] = scope }).Token;
        return await _client.SendAsync(new HttpRequestMessage(HttpMethod.Get,
            $"/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Callback)}")
        { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } });
    }

    [Theory]
    [InlineData("view_own,manage_projects", "view_own")]
    [InlineData("*", "view_own view_all manage_config")]
    public async Task An_app_gets_at_most_the_signed_in_users_permissions(string user, string granted)
    {
        var (clientId, secret) = await AppWithWideConsentAsync();

        var authorized = await AuthorizeAsAsync(user, clientId);
        authorized.StatusCode.Should().Be(HttpStatusCode.OK, await authorized.Content.ReadAsStringAsync());
        async Task<JsonElement> Exchange(Dictionary<string, string> form)
        {
            form["client_id"] = clientId;
            form["client_secret"] = secret;
            var r = await _client.PostAsync("/token", new FormUrlEncodedContent(form));
            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
            return await Json(r);
        }
        var pair = await Exchange(new()
        {
            ["grant_type"] = "authorization_code", ["redirect_uri"] = Callback,
            ["code"] = (await Json(authorized)).GetProperty("code").GetString()!,
        });
        var renewed = await Exchange(new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = pair.GetProperty("refresh_token").GetString()!,
        });

        pair.GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo(granted.Split(' '));
        renewed.GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo(granted.Split(' '));
    }

    [Fact]
    public async Task A_user_with_none_of_the_apps_permissions_gets_no_code()
    {
        var (clientId, _) = await AppWithWideConsentAsync();

        var refused = await AuthorizeAsAsync("execute_agents", clientId);

        refused.IsSuccessStatusCode.Should().BeFalse();
        (await Json(refused)).GetProperty("error").GetString().Should().Be("access_denied");
    }
}
