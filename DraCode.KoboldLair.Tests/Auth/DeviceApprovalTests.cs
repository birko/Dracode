using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Birko.Security;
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
/// Signing a device in over the server's own routes (TASK-348): its token carries at most what the person who approved it
/// holds, and an approved code is exchanged once.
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
}
