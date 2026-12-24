using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.Endpoints.Token;
using Birko.Security.OAuth.Server.Models;
using Birko.Security.OAuth.Server.Stores;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// Sign-in sessions for people who authenticated elsewhere (GitHub, TASK-033), kept by the Birko OAuth server
/// (TASK-108): its refresh tokens are hashed, rotated, reuse-checked and persisted with the OAuth stores, so a session
/// survives a server restart. Sessions belong to the public client <see cref="ClientId"/>, created on first use.
/// A renewal follows today's configuration (TASK-366): a person no longer allowed is signed out, and changed roles apply.
/// </summary>
public sealed class FederatedSessions(OAuthServer server, IOAuthClientStore clients, IRefreshTokenStore refreshTokens,
    IOptions<GitHubFederationConfiguration> gitHub)
{
    /// <summary>The OAuth client federated sessions are issued under. Only the <c>refresh_token</c> grant.</summary>
    public const string ClientId = "koboldlair-sign-in";

    private static readonly IReadOnlyList<string> AllPermissions =
    [
        KoboldLairPermissionChecker.ManageProjects,
        KoboldLairPermissionChecker.ExecuteAgents,
        KoboldLairPermissionChecker.ViewAll,
        KoboldLairPermissionChecker.ViewOwn,
        KoboldLairPermissionChecker.ManageUsers,
        KoboldLairPermissionChecker.ManageConfig
    ];

    private readonly SemaphoreSlim _clientLock = new(1, 1);

    /// <summary>Starts a session for <paramref name="sub"/> with the permissions its roles grant.</summary>
    /// <exception cref="FederationDeniedException">The roles grant no permission.</exception>
    public async Task<LoginResponse> IssueAsync(
        string sub, string displayName, IReadOnlyList<string> roles, string? email, CancellationToken ct = default)
    {
        var permissions = KoboldLairPermissionChecker.ExpandRolesToPermissions(roles);
        // An empty scope would be widened to everything the client allows, so a role set with no permission is refused.
        if (permissions.Count == 0)
            throw new FederationDeniedException($"The roles [{string.Join(", ", roles)}] grant no permission.");

        await EnsureClientAsync(ct).ConfigureAwait(false);

        var claims = new Dictionary<string, string>
        {
            ["name"] = displayName,
            ["roles"] = string.Join(",", roles)
        };
        if (!string.IsNullOrEmpty(email))
            claims["email"] = email;

        var response = await server.Token
            .IssueForSubjectAsync(ClientId, sub, string.Join(' ', permissions), claims, ct)
            .ConfigureAwait(false);
        return ToLoginResponse(response);
    }

    /// <summary>
    /// Renews a session through the server's <c>refresh_token</c> grant; null when the token is not valid or its person may
    /// no longer sign in, whose sessions all end.
    /// </summary>
    public async Task<LoginResponse?> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(refreshToken))
            return null;
        var record = await refreshTokens.GetByHashAsync(HashRefreshToken(refreshToken), ct).ConfigureAwait(false);
        if (record == null || record.ClientId != ClientId)
            return null;
        if (!gitHub.Value.Admits(record.UserId))
        {
            await refreshTokens.RevokeFamilyAsync(ClientId, record.UserId, ct).ConfigureAwait(false);
            return null;
        }

        try
        {
            var response = await server.Token.HandleAsync(new TokenRequest
            {
                GrantType = OAuthGrantTypes.RefreshToken,
                ClientId = ClientId,
                RefreshToken = refreshToken
            }, ct).ConfigureAwait(false);
            var renewed = ToLoginResponse(response);
            var roles = gitHub.Value.Roles();
            if (renewed.Roles.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(roles))
                return renewed;

            // The renewed pair carries the old roles: it is dropped unseen, and the session goes on with today's
            await RevokeAsync(renewed.RefreshToken, ct).ConfigureAwait(false);
            return await IssueAsync(record.UserId, renewed.Username, roles, record.Claims.GetValueOrDefault("email"), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OAuthServerException or FederationDeniedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>refresh_token</c> grant of the public <c>/token</c>, for other clients (a device, an app) a person approved:
    /// held to today's configuration too, so it ends with its person's sign-in and keeps no permission their roles lost. A
    /// sign-in session renews only through <see cref="RefreshAsync"/>.
    /// </summary>
    /// <exception cref="OAuthServerException">The token is not valid, or its person may no longer sign in.</exception>
    public async Task<TokenResponse> RenewForClientAsync(TokenRequest request, CancellationToken ct = default)
    {
        var refused = new OAuthServerException(OAuthErrorCodes.InvalidGrant, "Refresh token is invalid or expired.");
        if (request.ClientId == ClientId)
            throw refused;
        var record = string.IsNullOrEmpty(request.RefreshToken) ? null
            : await refreshTokens.GetByHashAsync(HashRefreshToken(request.RefreshToken), ct).ConfigureAwait(false);
        // Only a GitHub person has roles here; and only the token's own client may end its sessions
        if (record != null && record.ClientId == request.ClientId
            && record.UserId.StartsWith(GitHubFederationConfiguration.SubjectPrefix, StringComparison.Ordinal))
        {
            var held = KoboldLairPermissionChecker.ExpandRolesToPermissions(gitHub.Value.Roles());
            var scope = (request.Scope ?? record.Scope).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => !AllPermissions.Contains(s) || held.Contains(s)).ToList();
            if (!gitHub.Value.Admits(record.UserId) || scope.Count == 0)
            {
                await refreshTokens.RevokeFamilyAsync(record.ClientId, record.UserId, ct).ConfigureAwait(false);
                throw refused;
            }
            request.Scope = string.Join(' ', scope);
        }
        return await server.Token.HandleAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Ends the session that <paramref name="refreshToken"/> belongs to. Unknown tokens are ignored.</summary>
    public async Task RevokeAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(refreshToken))
            return;
        var record = await refreshTokens.GetByHashAsync(HashRefreshToken(refreshToken), ct).ConfigureAwait(false);
        if (record is { Revoked: false } && record.ClientId == ClientId)
            await refreshTokens.TryRevokeAsync(record, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The server's stored form of a refresh token: hex SHA-256 (Birko's internal ClientSecretHasher). Birko has no
    /// public single-token revoke yet; <c>FederatedSessionsTests</c> fails if the format changes.
    /// </summary>
    public static string HashRefreshToken(string refreshToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));

    private async Task EnsureClientAsync(CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = await clients.GetByClientIdAsync(ClientId, ct).ConfigureAwait(false);
            if (client == null)
            {
                await clients.CreateAsync(new OAuthClient
                {
                    ClientId = ClientId,
                    ClientType = OAuthClientType.Public,
                    Name = "KoboldLair sign-in sessions",
                    AllowedGrantTypes = [OAuthGrantTypes.RefreshToken],
                    AllowedScopes = [.. AllPermissions]
                }, ct: ct).ConfigureAwait(false);
            }
            else if (!client.AllowedScopes.ToHashSet().SetEquals(AllPermissions))
            {
                client.AllowedScopes = [.. AllPermissions];
                await clients.UpdateAsync(client, ct: ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private static LoginResponse ToLoginResponse(TokenResponse response)
    {
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(response.AccessToken).Claims.ToList();
        var roles = claims.FirstOrDefault(c => c.Type == "roles")?.Value;
        return new LoginResponse
        {
            Token = response.AccessToken,
            RefreshToken = response.RefreshToken ?? string.Empty,
            ExpiresAt = DateTime.UtcNow.AddSeconds(response.ExpiresIn),
            Roles = string.IsNullOrEmpty(roles) ? [] : [.. roles.Split(',')],
            Username = claims.FirstOrDefault(c => c.Type == "name")?.Value ?? string.Empty
        };
    }
}
