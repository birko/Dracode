using System.Net;
using Birko.Communication.WebSocket.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Client;

/// <summary>
/// The client host's <c>/dragon</c> and <c>/wyvern</c> sockets, relayed to the same paths on the KoboldLair server by
/// Birko's WebSocket proxy (TASK-140). The caller's own <c>?token=</c> is passed on (the host never attaches a token of
/// its own, TASK-119), and so is a <c>?sessionId=</c>, without which a reconnect could never resume its Dragon session
/// (TASK-151). The server certificate is validated unless <see cref="AllowInvalidCertificateKey"/> is set in
/// Development.
/// </summary>
public static class ServerSocketProxies
{
    public const string AllowInvalidCertificateKey = "KoboldLair:AllowInvalidServerCertificate";

    /// <summary>The paths relayed to the server.</summary>
    public static readonly string[] Paths = ["/dragon", "/wyvern"];

    /// <summary>True only when the opt-out is set and the host runs in Development; anywhere else it is ignored.</summary>
    public static bool AllowsInvalidCertificate(IConfiguration configuration, IHostEnvironment environment) =>
        environment.IsDevelopment() && configuration.GetValue<bool>(AllowInvalidCertificateKey);

    /// <param name="ownPagesOnly">
    /// Refuse a socket another site's page opens. For a server with sign-in off (TASK-380), which asks the socket for nothing.
    /// </param>
    public static void Map(WebApplication app, string serverUrl, bool ownPagesOnly = false)
    {
        if (ownPagesOnly)
            app.Use(async (context, next) =>
            {
                if (context.WebSockets.IsWebSocketRequest && !IsOwnPage(context))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next(context);
            });

        var allowInvalidCertificate = AllowsInvalidCertificate(app.Configuration, app.Environment);
        if (allowInvalidCertificate)
            app.Logger.LogWarning("{Key} is set: the server proxies accept any server certificate. Development only.",
                AllowInvalidCertificateKey);

        foreach (var path in Paths)
        {
            app.MapWebSocketProxy(path, new Uri(serverUrl.TrimEnd('/') + path), o =>
            {
                o.Credential = context => context.Request.Query["token"].ToString();
                o.CredentialTransport = WebSocketProxyCredentialTransport.QueryString;
                o.ForwardQueryParameters.Add("sessionId");
                o.DangerousAcceptAnyServerCertificate = allowInvalidCertificate;
            });
        }
    }

    /// <summary>
    /// No <c>Origin</c> (not a browser), or this host's own. From this machine the name must be a loopback one as well: another
    /// name is a site that points its own address here.
    /// </summary>
    private static bool IsOwnPage(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var page)
            && string.Equals(page.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)
            && (page.IsLoopback || context.Connection.RemoteIpAddress is { } remote
                && !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote));
    }
}
