using System.Net;
using Birko.Security.Authentication;
using DraCode.KoboldLair.Server.Auth;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Auth;

/// <summary>
/// Sign-in on a public URL (TASK-275): the allowlist as a list, the client's origins for CORS, forwarded headers from a
/// trusted proxy, and the guard that keeps a server with sign-in off from running beyond loopback.
/// </summary>
public class PublicAccessTests
{
    private const string Secret = "test-secret-key-at-least-32-characters-long-xyz";

    // ── The allowlist ──

    [Fact]
    public void The_allowlist_takes_a_comma_separated_list_added_to_the_listed_ids()
    {
        var gitHub = new GitHubFederationConfiguration { AllowedGitHubIds = [7], AllowedGitHubIdsCsv = " 12, 34;7 ,, 56 " };

        PublicAccess.MergeAllowedIds(gitHub);

        gitHub.AllowedGitHubIds.Should().Equal(7, 12, 34, 56);
    }

    [Fact]
    public void An_allowlist_entry_that_is_not_a_number_refuses_naming_the_setting()
    {
        var gitHub = new GitHubFederationConfiguration { AllowedGitHubIdsCsv = "12,octocat" };

        var merge = () => PublicAccess.MergeAllowedIds(gitHub);

        merge.Should().Throw<InvalidOperationException>().WithMessage("*AllowedGitHubIdsCsv*'octocat'*");
    }

    [Fact]
    public void The_server_reads_the_list_from_configuration()
    {
        using var factory = Host(new() { ["Authentication:GitHub:AllowedGitHubIdsCsv"] = "101,202" });

        factory.Services.GetRequiredService<IOptions<GitHubFederationConfiguration>>().Value.AllowedGitHubIds
            .Should().Contain([101L, 202L]);
    }

    // ── Origins and CORS ──

    [Theory]
    [InlineData("https://KL.example.com/app/", "https://kl.example.com")]
    [InlineData("http://localhost:57088/", "http://localhost:57088")]
    [InlineData("https://kl.example.com:8443", "https://kl.example.com:8443")]
    [InlineData("ftp://kl.example.com", null)]
    [InlineData("kl.example.com", null)]
    [InlineData("", null)]
    public void An_origin_is_the_scheme_host_and_port_of_a_url(string url, string? origin) =>
        PublicAccess.OriginOf(url).Should().Be(origin);

    [Fact]
    public void With_sign_in_on_only_the_client_origins_are_allowed()
    {
        var allowed = PublicAccess.AllowedOrigins(
            new NetworkOptions { ClientOrigins = "https://kl.example.com/, https://other.example.com" },
            new GitHubFederationConfiguration());

        PublicAccess.IsOriginAllowed("https://kl.example.com", true, allowed).Should().BeTrue();
        PublicAccess.IsOriginAllowed("https://other.example.com", true, allowed).Should().BeTrue();
        PublicAccess.IsOriginAllowed("https://evil.example.com", true, allowed).Should().BeFalse();
        PublicAccess.IsOriginAllowed("http://localhost:57088", true, allowed).Should().BeFalse();
        PublicAccess.IsOriginAllowed("null", true, allowed).Should().BeFalse();
    }

    [Fact]
    public void With_no_client_origin_the_post_login_redirect_names_the_client()
    {
        var allowed = PublicAccess.AllowedOrigins(new NetworkOptions(),
            new GitHubFederationConfiguration { Enabled = true, PostLoginRedirectUri = "https://kl.example.com/" });

        allowed.Should().Equal("https://kl.example.com");
    }

    [Fact]
    public void With_github_sign_in_off_its_post_login_redirect_decides_nothing()
    {
        // TASK-279: the shipped appsettings.json names the server's own port here, and the web client was refused
        var allowed = PublicAccess.AllowedOrigins(new NetworkOptions(),
            new GitHubFederationConfiguration { Enabled = false, PostLoginRedirectUri = "https://localhost:57085/" });

        allowed.Should().BeEmpty();
        PublicAccess.IsOriginAllowed("http://localhost:57088", true, allowed).Should().BeTrue();
        PublicAccess.IsOriginAllowed("https://kl.example.com", true, allowed).Should().BeFalse();
    }

    [Fact]
    public void With_nothing_configured_sign_in_on_allows_loopback_origins_only()
    {
        var allowed = PublicAccess.AllowedOrigins(new NetworkOptions(), new GitHubFederationConfiguration());

        PublicAccess.IsOriginAllowed("http://localhost:57088", true, allowed).Should().BeTrue();
        PublicAccess.IsOriginAllowed("http://127.0.0.1:57088", true, allowed).Should().BeTrue();
        PublicAccess.IsOriginAllowed("https://kl.example.com", true, allowed).Should().BeFalse();
    }

    [Fact]
    public void With_sign_in_off_any_origin_is_allowed() =>
        PublicAccess.IsOriginAllowed("https://anywhere.example.com", false, new HashSet<string>()).Should().BeTrue();

    [Fact]
    public void A_client_origin_that_is_not_a_url_refuses_naming_the_setting()
    {
        var read = () => PublicAccess.AllowedOrigins(new NetworkOptions { ClientOrigins = "kl.example.com" },
            new GitHubFederationConfiguration());

        read.Should().Throw<InvalidOperationException>().WithMessage("*KoboldLair:Network:ClientOrigins*'kl.example.com'*");
    }

    [Fact]
    public async Task The_server_answers_cors_only_for_the_client_origin_when_sign_in_is_on()
    {
        using var factory = Host(new()
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["KoboldLair:Network:ClientOrigins"] = "https://kl.example.com",
        });
        var http = factory.CreateClient();

        (await AllowOriginAsync(http, "https://kl.example.com")).Should().Be("https://kl.example.com");
        (await AllowOriginAsync(http, "https://evil.example.com")).Should().BeNull();
    }

    [Fact]
    public async Task With_sign_in_on_and_the_shipped_settings_the_local_web_client_passes_cors()
    {
        // TASK-279: appsettings.json's GitHub section (sign-in off, redirect to the server's own port) stays as shipped
        using var factory = Host(new() { ["Authentication:Jwt:Enabled"] = "true" });
        var http = factory.CreateClient();

        (await AllowOriginAsync(http, "http://localhost:57088")).Should().Be("http://localhost:57088");
        (await AllowOriginAsync(http, "https://evil.example.com")).Should().BeNull();
    }

    [Fact]
    public async Task The_server_answers_cors_for_any_origin_when_sign_in_is_off()
    {
        using var factory = Host(new());
        var http = factory.CreateClient();

        (await AllowOriginAsync(http, "https://anywhere.example.com")).Should().Be("*");
    }

    private static async Task<string?> AllowOriginAsync(HttpClient http, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Origin", origin);
        var response = await http.SendAsync(request);
        return response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values.Single() : null;
    }

    // ── Forwarded headers ──

    [Fact]
    public async Task Behind_a_trusted_proxy_a_forwarded_https_request_is_https()
    {
        await using var app = ForwardingApp("10.0.0.0/24");

        (await SchemeSeenAsync(app, "10.0.0.5", "https")).Should().Be("https");
    }

    [Fact]
    public async Task A_forwarded_header_from_anyone_else_is_ignored()
    {
        await using var app = ForwardingApp("10.0.0.0/24");

        (await SchemeSeenAsync(app, "192.168.1.9", "https")).Should().Be("http");
    }

    [Fact]
    public async Task With_no_proxy_listed_nobody_is_trusted()
    {
        await using var app = ForwardingApp("");

        (await SchemeSeenAsync(app, "10.0.0.5", "https")).Should().Be("http");
    }

    [Fact]
    public void The_server_registers_the_trusted_proxies()
    {
        using var factory = Host(new());

        factory.Services.GetService<TrustedProxySettings>().Should().NotBeNull();
    }

    [Fact]
    public async Task The_sign_in_cookie_is_secure_on_an_https_request()
    {
        using var factory = Host(new()
        {
            ["Authentication:Jwt:Enabled"] = "true",
            ["Authentication:GitHub:Enabled"] = "true",
            ["Authentication:GitHub:ClientId"] = "client",
            ["Authentication:GitHub:ClientSecret"] = "secret",
            ["Authentication:GitHub:RedirectUri"] = "https://kl.example.com/auth/github/callback",
        });
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
        });

        var response = await http.GetAsync("/auth/github/login");

        response.Headers.GetValues("Set-Cookie").Should().ContainSingle(c => c.StartsWith(GitHubAuthEndpoints.BindingCookie))
            .Which.Should().Contain("secure");
    }

    private static WebApplication ForwardingApp(string trustedProxies)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KoboldLair:Network:TrustedProxies"] = trustedProxies,
        });
        builder.Services.AddKoboldLairForwardedHeaders(builder.Configuration);
        var app = builder.Build();
        app.MapGet("/", (HttpContext context) => context.Request.Scheme);
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    private static async Task<string> SchemeSeenAsync(WebApplication app, string peer, string forwardedProto)
    {
        var context = await app.GetTestServer().SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/";
            c.Request.Scheme = "http";
            c.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
            c.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            c.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        });
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    // ── The open-access guard ──

    [Theory]
    [InlineData(false, false, "http://0.0.0.0:8080", true)]
    [InlineData(false, false, "http://[::]:8080", true)]
    [InlineData(false, false, "http://192.168.1.5:8080", true)]
    [InlineData(false, false, "http://127.0.0.1:57087", false)]
    [InlineData(false, false, "http://localhost:57087", false)]
    [InlineData(false, false, "http://[::1]:57087", false)]
    [InlineData(true, false, "http://0.0.0.0:8080", false)]
    [InlineData(false, true, "http://0.0.0.0:8080", false)]
    public void A_server_is_open_only_with_sign_in_off_beyond_loopback(bool signIn, bool allowOpen, string address, bool open) =>
        (PublicAccess.OpenAccessProblem(signIn, allowOpen, [address]) is not null).Should().Be(open);

    [Fact]
    public void No_known_address_is_not_open() =>
        PublicAccess.OpenAccessProblem(false, false, []).Should().BeNull();

    [Fact]
    public void The_reason_names_the_settings() =>
        PublicAccess.OpenAccessProblem(false, false, ["http://0.0.0.0:8080"]).Should()
            .Contain("Authentication:Jwt:Enabled").And.Contain("KoboldLair:Network:AllowOpenAccess");

    /// <summary>
    /// The guard stops the server at <c>ApplicationStarted</c>, so Program's <c>app.Run()</c> returns and disposes the
    /// host on the app's own thread while <c>StartServer</c> is still reading the bound addresses from it: when the app's
    /// thread is first, <c>StartServer</c> throws <see cref="ObjectDisposedException"/> (TASK-315: 2 runs in 150, more
    /// often in a loaded full suite). So the lifetime is taken from the app as it starts, and a host already gone is the
    /// server having stopped, not a failure.
    /// </summary>
    [Fact]
    public async Task With_sign_in_off_on_every_interface_the_server_refuses_requests_and_stops()
    {
        var exitCode = Environment.ExitCode;
        var started = new LifetimeOf();
        var factory = Factory(new()
        {
            ["Authentication:Jwt:Enabled"] = "false",
            ["KoboldLair:Network:AllowOpenAccess"] = "false",
        }).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter>(started)));
        factory.UseKestrel(k => k.ListenAnyIP(0));
        try
        {
            var stillUp = true;
            try { factory.StartServer(); }
            catch (ObjectDisposedException) { stillUp = false; }

            started.Lifetime.Should().NotBeNull("the app started");
            started.Lifetime!.ApplicationStopping.IsCancellationRequested.Should().BeTrue("the server refuses to run");
            Environment.ExitCode.Should().Be(1);

            // Until it has stopped, a request is answered 503 with the reason; after, nothing answers
            if (stillUp)
            {
                try
                {
                    var response = await GetRootAsync(factory);
                    response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                    (await response.Content.ReadAsStringAsync()).Should().Contain("KoboldLair:Network:AllowOpenAccess");
                }
                catch (HttpRequestException) { }
            }
        }
        finally
        {
            Environment.ExitCode = exitCode;
            Stop(factory);
        }
    }

    /// <summary>Takes the app's lifetime as its pipeline is built, before the guard can stop and dispose it.</summary>
    private sealed class LifetimeOf : IStartupFilter
    {
        public IHostApplicationLifetime? Lifetime { get; private set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            Lifetime = app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>();
            next(app);
        };
    }

    [Fact]
    public async Task With_sign_in_off_on_loopback_the_server_runs()
    {
        var factory = Kestrel(signIn: false, allowOpen: false, k => k.Listen(IPAddress.Loopback, 0));
        try { (await GetRootAsync(factory)).StatusCode.Should().Be(HttpStatusCode.OK); }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task With_open_access_allowed_the_server_runs_on_every_interface()
    {
        var factory = Kestrel(signIn: false, allowOpen: true, k => k.ListenAnyIP(0));
        try { (await GetRootAsync(factory)).StatusCode.Should().Be(HttpStatusCode.OK); }
        finally { Stop(factory); }
    }

    [Fact]
    public async Task With_sign_in_on_the_server_runs_on_every_interface()
    {
        var factory = Kestrel(signIn: true, allowOpen: false, k => k.ListenAnyIP(0));
        try { (await GetRootAsync(factory)).StatusCode.Should().Be(HttpStatusCode.OK); }
        finally { Stop(factory); }
    }

    private static WebApplicationFactory<Program> Kestrel(bool signIn, bool allowOpen, Action<KestrelServerOptions> listen)
    {
        var factory = Factory(new()
        {
            ["Authentication:Jwt:Enabled"] = signIn ? "true" : "false",
            ["KoboldLair:Network:AllowOpenAccess"] = allowOpen ? "true" : "false",
        });
        factory.UseKestrel(listen);
        factory.StartServer();
        return factory;
    }

    private static async Task<HttpResponseMessage> GetRootAsync(WebApplicationFactory<Program> factory)
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{factory.ClientOptions.BaseAddress.Port}") };
        return await http.GetAsync("/");
    }

    private static void Stop(WebApplicationFactory<Program> factory)
    {
        try { factory.Dispose(); }
        catch (AggregateException) { }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    // ── Hosts ──

    private static WebApplicationFactory<Program> Host(Dictionary<string, string?> settings)
    {
        var factory = Factory(settings);
        factory.StartServer();
        return factory;
    }

    private static WebApplicationFactory<Program> Factory(Dictionary<string, string?> settings)
    {
        var config = new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Enabled"] = "false",
            ["Authentication:Jwt:Secret"] = Secret,
            ["Authentication:Jwt:Issuer"] = "KoboldLair",
            ["Authentication:Jwt:Audience"] = "KoboldLair",
            ["KoboldLair:ProjectsPath"] = Path.Combine(Path.GetTempPath(), "kl-public-access-tests", Guid.NewGuid().ToString("N")),
        };
        foreach (var (key, value) in settings) config[key] = value;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(config));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }
}
