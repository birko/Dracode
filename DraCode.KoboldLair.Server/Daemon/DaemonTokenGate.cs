using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Birko.Security.AspNetCore;

namespace DraCode.KoboldLair.Server.Daemon;

/// <summary>The daemon's token for this start (TASK-049): written to <c>daemon.json</c>, which only its owner can read.</summary>
public sealed class DaemonToken
{
    public string Value { get; } = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Compared in constant time.</summary>
    public bool Matches(string? presented) =>
        presented != null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(Value));
}

/// <summary>
/// The daemon's door (TASK-049). A request carrying the token (<c>Authorization: Bearer</c>, or <c>?token=</c> for a
/// socket) runs as the daemon's owner with every permission. Without it: with JWT off, nothing gets in (401); with JWT
/// on, the JWT rules decide as on any server (a valid JWT passes, sign-in stays open). The open loopback bypass is never
/// used by a daemon: it would let in every local user.
/// </summary>
public sealed class DaemonTokenGate(RequestDelegate next, DaemonToken token, BirkoSecurityOptions security, bool jwtEnabled)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (token.Matches(Presented(context)))
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                var claims = security.Jwt.Claims;
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(claims.PermissionClaim, "*"),
                    new Claim(claims.UserIdClaim, Guid.Empty.ToString()),
                ], authenticationType: "DaemonToken"));
            }
            return next(context);
        }

        // With JWT off a JWT counts for nothing: with no secret set it is checked with the public development one (TASK-380)
        if (jwtEnabled)
            return next(context);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private static string? Presented(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header["Bearer ".Length..].Trim();
        var query = context.Request.Query["token"].ToString();
        return query.Length > 0 ? query : null;
    }
}
