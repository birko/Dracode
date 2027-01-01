using System.Security.Cryptography;
using Birko.Communication.OAuth;
using Birko.Communication.OAuth.Providers;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// Minimal-API surface for GitHub federation (TASK-033). <c>/auth/github/login</c> redirects the
/// browser to GitHub; <c>/auth/github/callback</c> validates the CSRF <c>state</c>, exchanges the
/// code, federates to a DraCode token, and hands it to the SPA via the URL fragment. Mapped only
/// when <c>Authentication:GitHub:Enabled</c> is true (and JWT is enabled — see Program.cs).
/// The state store, the code exchanger and the user client are Birko's (TASK-111).
/// </summary>
public static class GitHubAuthEndpoints
{
    /// <summary>
    /// The cookie that ties a sign-in's <c>state</c> to the browser that started it, so a callback URL sent to someone
    /// else cannot sign them in as the sender (login CSRF).
    /// </summary>
    public const string BindingCookie = "kl_github_signin";

    /// <summary>How long a started sign-in may take, and how long its state and cookie live.</summary>
    public static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(5);

    private const string CookiePath = "/auth/github";

    public static void MapGitHubAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/auth/github/login", HandleLogin);
        app.MapGet("/auth/github/callback", HandleCallback);
    }

    /// <summary>The web-flow settings for GitHub from the configuration.</summary>
    public static OAuthSettings WebFlowSettings(GitHubFederationConfiguration cfg) =>
        GitHubOAuthProvider.CreateWebFlowSettings(cfg.ResolveClientId(), cfg.ResolveClientSecret(), cfg.RedirectUri, cfg.Scope);

    private static async Task<IResult> HandleLogin(
        HttpContext ctx,
        IOptions<GitHubFederationConfiguration> config,
        IOAuthStateStore stateStore)
    {
        var binding = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var state = await stateStore.CreateAsync(binding, ct: ctx.RequestAborted).ConfigureAwait(false);

        // Lax: GitHub's redirect back is a top-level GET, which a Lax cookie goes along with.
        ctx.Response.Cookies.Append(BindingCookie, binding, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = ctx.Request.IsHttps,
            Path = CookiePath,
            MaxAge = SignInLifetime,
        });

        var authUrl = new OAuthClient(WebFlowSettings(config.Value)).BuildAuthorizationUrl(state);
        return Results.Redirect(authUrl);
    }

    private static async Task<IResult> HandleCallback(
        HttpContext ctx,
        IOptions<GitHubFederationConfiguration> config,
        IOAuthStateStore stateStore,
        IOAuthCodeExchanger exchanger,
        GitHubFederationService federation)
    {
        var query = ctx.Request.Query;
        var code = query["code"].ToString();
        var state = query["state"].ToString();
        var binding = ctx.Request.Cookies[BindingCookie];
        ctx.Response.Cookies.Delete(BindingCookie, new CookieOptions { Path = CookiePath });

        // CSRF guard: a state we issued, unexpired, single-use, presented by the browser it was issued to. Never reflected.
        if (string.IsNullOrEmpty(binding)
            || await stateStore.TryConsumeAsync(state, binding, ctx.RequestAborted).ConfigureAwait(false) is null)
            return Results.BadRequest(new { error = "invalid_state" });

        if (string.IsNullOrEmpty(code))
            return Results.BadRequest(new { error = "missing_code" });

        string gitHubToken;
        try
        {
            gitHubToken = (await exchanger.ExchangeAsync(code, ct: ctx.RequestAborted).ConfigureAwait(false)).AccessToken;
        }
        catch (Exception ex) when (GitHubFailed(ex, ctx))
        {
            return Results.BadRequest(new { error = "code_exchange_failed", detail = ex.Message });
        }

        LoginResponse login;
        try
        {
            login = await federation.FederateAsync(gitHubToken, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (FederationDeniedException ex)
        {
            return Results.Json(new { error = "forbidden", detail = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception ex) when (GitHubFailed(ex, ctx))
        {
            return Results.Json(new { error = "github_unavailable", detail = "GitHub did not say who is signing in. Try again in a moment." },
                statusCode: StatusCodes.Status502BadGateway);
        }

        // Hand the tokens to the SPA via the URL fragment — it never reaches the server/logs; the
        // SPA reads location.hash and stores it as authToken (TASK-056). PostLoginRedirectUri is a
        // fixed config value, never request-reflected (open-redirect guard).
        var redirect = $"{config.Value.PostLoginRedirectUri}#access_token={Uri.EscapeDataString(login.Token)}" +
                       $"&refresh_token={Uri.EscapeDataString(login.RefreshToken)}" +
                       $"&expires_at={Uri.EscapeDataString(login.ExpiresAt.ToString("o"))}";
        return Results.Redirect(redirect);
    }

    /// <summary>GitHub refused, could not be reached or did not answer in time; not the browser giving up.</summary>
    private static bool GitHubFailed(Exception ex, HttpContext ctx) =>
        ex is OAuthException or HttpRequestException
        || ex is TaskCanceledException && !ctx.RequestAborted.IsCancellationRequested;
}
