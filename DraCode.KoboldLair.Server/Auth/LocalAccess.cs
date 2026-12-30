using System.Net;
using System.Security.Claims;
using Birko.Security.AspNetCore;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// A server with sign-in off (TASK-380): a request from this machine runs as the local user, who owns what the local
/// Dragon creates, so the web client shows the projects. Any other request stays nobody, and <c>/api/v1</c> answers it 401.
/// A daemon does not use this: its token is its door.
/// </summary>
public static class LocalAccess
{
    public const string AuthenticationType = "LocalUser";

    /// <summary>After <c>UseAuthentication</c>, whose answer it replaces.</summary>
    public static void UseLocalAccess(this WebApplication app)
    {
        var origins = PublicAccess.AllowedOrigins(
            app.Services.GetRequiredService<IOptions<NetworkOptions>>().Value,
            app.Services.GetRequiredService<IOptions<GitHubFederationConfiguration>>().Value);
        var claims = app.Services.GetRequiredService<BirkoSecurityOptions>().Jwt.Claims;

        app.Use(async (context, next) =>
        {
            // CORS only hides an answer from another site's page. Nothing here asks who the caller is, so the request itself
            // is refused, a socket's upgrade included
            if (!IsFromTheClient(context.Request, origins))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync(
                    $"This page may not use the server. The web client's address goes in {NetworkOptions.SectionName}:ClientOrigins.");
                return;
            }

            // A token says nothing here: with sign-in off and no secret set, tokens are checked with the public development one
            context.User = new ClaimsPrincipal(IsLocal(context)
                ? new ClaimsIdentity(
                [
                    new Claim(claims.PermissionClaim, "*"),
                    new Claim(claims.UserIdClaim, Services.DragonService.LoopbackOwnerSub),
                ], AuthenticationType)
                : new ClaimsIdentity());
            await next(context);
        });
    }

    /// <summary>Not a browser's cross-site request: no <c>Origin</c>, the web client's, or a page of this server's own.</summary>
    private static bool IsFromTheClient(HttpRequest request, IReadOnlySet<string> origins)
    {
        var origin = request.Headers.Origin.ToString();
        return origin.Length == 0
            || PublicAccess.IsOriginAllowed(origin, origins)
            || PublicAccess.IsLoopbackHost(request.Host.Host)
               && string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Made on this machine, to a loopback name: a proxy's request is somebody else's, and another name is a site that
    /// points its own address here.
    /// </summary>
    private static bool IsLocal(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote
        && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote)
        && !context.Request.Headers.ContainsKey("X-Forwarded-For")
        && !context.Request.Headers.ContainsKey("Forwarded")
        && PublicAccess.IsLoopbackHost(context.Request.Host.Host);
}
