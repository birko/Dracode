using Birko.Security.AspNetCore;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// <c>KoboldLair:Network</c>: what a server on a public address needs (TASK-275). The lists are comma-separated, so one
/// <c>.env</c> line carries several entries.
/// </summary>
public sealed class NetworkOptions
{
    public const string SectionName = "KoboldLair:Network";

    /// <summary>Reverse proxies whose <c>X-Forwarded-*</c> headers are believed: addresses or CIDR networks.</summary>
    public string TrustedProxies { get; set; } = string.Empty;

    /// <summary>The web client's origins (or URLs), the only ones CORS allows while sign-in is on.</summary>
    public string ClientOrigins { get; set; } = string.Empty;

    /// <summary>Lets a server with sign-in off listen beyond loopback. Off: such a server refuses to run.</summary>
    public bool AllowOpenAccess { get; set; }
}

/// <summary>Sign-in on a public URL (TASK-275): the allowlist as a list, forwarded headers, CORS, and the open-access guard.</summary>
public static class PublicAccess
{
    public const string AllowOpenAccessSetting = "KoboldLair:Network:AllowOpenAccess";

    /// <summary>The entries of a comma- (or semicolon-, or space-) separated list, blanks dropped.</summary>
    public static IReadOnlyList<string> SplitList(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// <c>Authentication:GitHub:AllowedGitHubIdsCsv</c>'s ids added to <c>AllowedGitHubIds</c>. A non-number throws,
    /// naming the setting, so a mistyped allowlist refuses to start rather than letting fewer people in than meant.
    /// </summary>
    public static void MergeAllowedIds(GitHubFederationConfiguration gitHub)
    {
        foreach (var entry in SplitList(gitHub.AllowedGitHubIdsCsv))
        {
            if (!long.TryParse(entry, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                throw new InvalidOperationException(
                    $"Authentication:GitHub:AllowedGitHubIdsCsv has '{entry}', which is not a numeric GitHub user id.");
            if (!gitHub.AllowedGitHubIds.Contains(id))
                gitHub.AllowedGitHubIds.Add(id);
        }
    }

    /// <summary><c>scheme://host[:port]</c> of an absolute http(s) URL, as a browser sends it in <c>Origin</c>; null otherwise.</summary>
    public static string? OriginOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    /// <summary>
    /// The origins CORS allows while sign-in is on: <see cref="NetworkOptions.ClientOrigins"/>, else, with GitHub sign-in
    /// on, the origin of GitHub's post-login redirect (where the client lives). Empty means loopback origins only. With
    /// GitHub sign-in off the redirect is not read (TASK-279): the shipped one names the server's own port, and the
    /// local web client was refused.
    /// </summary>
    public static IReadOnlySet<string> AllowedOrigins(NetworkOptions network, GitHubFederationConfiguration gitHub)
    {
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in SplitList(network.ClientOrigins))
            origins.Add(OriginOf(entry) ?? throw new InvalidOperationException(
                $"{NetworkOptions.SectionName}:ClientOrigins has '{entry}', which is not an http(s) URL."));
        if (origins.Count == 0 && gitHub.Enabled && OriginOf(gitHub.PostLoginRedirectUri) is { } client)
            origins.Add(client);
        return origins;
    }

    /// <summary>Whether CORS lets <paramref name="origin"/> in: any origin with sign-in off, else the allowed ones.</summary>
    public static bool IsOriginAllowed(string origin, bool signInOn, IReadOnlySet<string> allowed)
    {
        if (!signInOn) return true;
        var normalised = OriginOf(origin);
        if (normalised is null) return false;
        return allowed.Count > 0
            ? allowed.Contains(normalised)
            : IsLoopbackHost(new Uri(normalised).Host);
    }

    /// <summary>
    /// CORS decided from the runtime options (a test host's included): with sign-in on, only the client's origins.
    /// </summary>
    public static IServiceCollection AddKoboldLairCors(this IServiceCollection services)
    {
        services.AddCors();
        services.AddOptions<CorsOptions>()
            .Configure<IOptions<NetworkOptions>, IOptions<JwtAuthenticationConfiguration>, IOptions<GitHubFederationConfiguration>>(
                (cors, network, jwt, gitHub) =>
                {
                    var signInOn = jwt.Value.Enabled;
                    var allowed = signInOn ? AllowedOrigins(network.Value, gitHub.Value) : new HashSet<string>();
                    cors.AddDefaultPolicy(policy =>
                    {
                        if (signInOn)
                            policy.SetIsOriginAllowed(origin => IsOriginAllowed(origin, true, allowed));
                        else
                            policy.AllowAnyOrigin();
                        policy.AllowAnyMethod().AllowAnyHeader();
                    });
                });
        return services;
    }

    /// <summary>
    /// Believes <c>X-Forwarded-For</c> and <c>-Proto</c> from the proxies in <c>Birko:ForwardedHeaders</c> and
    /// <c>KoboldLair:Network:TrustedProxies</c> (Birko's forwarded headers): behind a TLS proxy a request is https, so the
    /// sign-in cookie is Secure. None listed trusts nobody.
    /// </summary>
    public static IServiceCollection AddKoboldLairForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var extra = SplitList(configuration.GetSection(NetworkOptions.SectionName)[nameof(NetworkOptions.TrustedProxies)]);
        return services.AddBirkoForwardedHeaders(options =>
        {
            configuration.GetSection(BirkoForwardedHeadersOptions.SectionName).Bind(options);
            foreach (var proxy in extra)
                if (!options.TrustedProxies.Contains(proxy))
                    options.TrustedProxies.Add(proxy);
        });
    }

    /// <summary>
    /// Why a server must not run open, or null. Open means sign-in off on a server some bound address of which is
    /// not loopback (a wildcard bind included). No known address (an in-memory test server) is not open.
    /// </summary>
    public static string? OpenAccessProblem(bool signInOn, bool allowOpenAccess, IEnumerable<string>? boundAddresses)
    {
        if (signInOn || allowOpenAccess) return null;
        var exposed = (boundAddresses ?? []).Where(a => !string.IsNullOrWhiteSpace(a) && !IsLoopbackAddress(a)).ToList();
        if (exposed.Count == 0) return null;
        return $"Sign-in is off (Authentication:Jwt:Enabled is false) and the server listens on {string.Join(", ", exposed)}, " +
               "which is not loopback: anyone who reaches it could prompt Dragon and run Kobolds on your providers. " +
               $"Turn sign-in on, listen on loopback only, or set {AllowOpenAccessSetting}=true if it is meant to be open.";
    }

    private static bool IsLoopbackAddress(string address)
    {
        var trimmed = address.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && !Uri.TryCreate("http://" + trimmed, UriKind.Absolute, out uri))
            return false;
        return IsLoopbackHost(uri.Host);
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && System.Net.IPAddress.IsLoopback(ip));

    /// <summary>
    /// The open-access guard: with sign-in off, outside a daemon, and <see cref="NetworkOptions.AllowOpenAccess"/> off,
    /// a server bound beyond loopback refuses every request (503) and stops once started, exit code 1.
    /// </summary>
    public static void UseOpenAccessGuard(this WebApplication app, bool signInOn, bool isDaemon)
    {
        if (signInOn || isDaemon) return;
        var allowOpen = app.Services.GetRequiredService<IOptions<NetworkOptions>>().Value.AllowOpenAccess;
        if (allowOpen)
        {
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                if (OpenAccessProblem(false, false, BoundAddresses(app)) is not null)
                    app.Logger.LogWarning("⚠ Sign-in is off and the server listens beyond loopback: {Setting} lets anyone in.",
                        AllowOpenAccessSetting);
            });
            return;
        }

        app.Use(async (context, next) =>
        {
            if (OpenAccessProblem(false, false, BoundAddresses(app)) is { } problem)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync(problem);
                return;
            }
            await next(context);
        });
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (OpenAccessProblem(false, false, BoundAddresses(app)) is not { } problem) return;
            app.Logger.LogCritical("Refusing to run: {Problem}", problem);
            Environment.ExitCode = 1;
            app.Lifetime.StopApplication();
        });
    }

    private static ICollection<string>? BoundAddresses(WebApplication app) =>
        app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
}
