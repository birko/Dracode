using Birko.Communication.WebSocket.Proxy;
using Microsoft.AspNetCore.Builder;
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

    public static void Map(WebApplication app, string serverUrl)
    {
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
}
