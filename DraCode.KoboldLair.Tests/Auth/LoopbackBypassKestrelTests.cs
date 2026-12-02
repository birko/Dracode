using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>
/// The daemon loopback bypass (TASK-111, on Birko's <c>UseBirkoLoopbackBypass</c>): still switched by
/// <c>Authentication:Daemon:LoopbackBypass</c>, now decided from the addresses Kestrel actually bound. Real Kestrel,
/// since a test server binds nothing.
/// </summary>
public class LoopbackBypassKestrelTests
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";

    private static WebApplicationFactory<Program> Start(bool bypass, Action<KestrelServerOptions>? listen = null)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["Authentication:Daemon:LoopbackBypass"] = bypass ? "true" : "false",
            ["KoboldLair:ProjectsPath"] = Path.Combine(Path.GetTempPath(), "kl-loopback-tests", Guid.NewGuid().ToString("N")),
            // What the server is told to bind: loopback. DraCode used to decide from this alone.
            ["urls"] = "http://127.0.0.1:0",
        };
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
        if (listen is null) factory.UseKestrel(); else factory.UseKestrel(listen);
        factory.StartServer();
        return factory;
    }

    private static async Task<HttpStatusCode> WhoAmIWithoutTokenAsync(WebApplicationFactory<Program> factory)
    {
        var port = factory.ClientOptions.BaseAddress.Port;
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        return (await http.GetAsync("/api/v1/whoami")).StatusCode;
    }

    private static void Stop(WebApplicationFactory<Program> factory)
    {
        try { factory.Dispose(); }
        catch (AggregateException) { }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task On_and_bound_to_loopback_a_request_needs_no_token()
    {
        var factory = Start(bypass: true);
        try { (await WhoAmIWithoutTokenAsync(factory)).Should().Be(HttpStatusCode.OK); }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task Off_a_request_without_a_token_is_401()
    {
        var factory = Start(bypass: false);
        try { (await WhoAmIWithoutTokenAsync(factory)).Should().Be(HttpStatusCode.Unauthorized); }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task On_but_bound_to_every_interface_a_request_without_a_token_is_401_whatever_the_urls_say()
    {
        var factory = Start(bypass: true, listen: k => k.ListenAnyIP(0));
        try { (await WhoAmIWithoutTokenAsync(factory)).Should().Be(HttpStatusCode.Unauthorized); }
        finally { Stop(factory); }
    }
}
