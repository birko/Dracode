using System.Security.Claims;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.Endpoints.ClientRegistration;
using Birko.Security.OAuth.Server.Endpoints.Token;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// Service accounts (TASK-035, FEATURE-019 D14): a <c>client_credentials</c> token acts as <c>service:&lt;name&gt;</c>.
/// Birko's grant authenticates the client and narrows its scope; this only names the account, and records who registered
/// a client (TASK-110).
/// </summary>
public static class ServiceAccounts
{
    /// <summary>What a service account's subject starts with; its client's name follows.</summary>
    public const string SubjectPrefix = "service:";

    /// <summary>The token's subject is <c>service:&lt;client name&gt;</c> (the client id when it has no name), with a
    /// <c>name</c> claim.</summary>
    public static Task ShapeToken(ClientCredentialsTokenContext context, CancellationToken cancellationToken)
    {
        var name = string.IsNullOrEmpty(context.Client.Name) ? context.Client.ClientId : context.Client.Name;
        context.Subject = SubjectPrefix + name;
        context.Claims["name"] = name;
        return Task.CompletedTask;
    }

    /// <summary>
    /// The admin who registers a client owns it, so it shows in their Settings → API keys (TASK-162). Should this throw,
    /// Birko deletes the client again and no 201 is sent. So it does for a name another client has (TASK-365): the two would
    /// act as one <c>service:&lt;name&gt;</c>.
    /// </summary>
    public static async Task RecordOwnerAsync(ClientRegistrationResponse client, HttpContext http, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(client.Name)
            && await http.RequestServices.GetRequiredService<OAuthClientNames>().ExistsAsync(client.Name, client.ClientId))
            throw new OAuthServerException(OAuthErrorCodes.InvalidRequest, $"A client named '{client.Name}' already exists; names must be unique.");
        var owner = http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? http.User.FindFirst("sub")?.Value ?? "";
        await http.RequestServices.GetRequiredService<ServiceKeyRegistry>()
            .AddAsync(new ServiceKey(client.ClientId, owner, client.Name, client.CreatedAt));
    }
}
