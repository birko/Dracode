using Birko.Security.AspNetCore;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.Stores;
using Birko.Security.OAuth.Server.Models;
using Birko.Security.OAuth.Server.Endpoints.ClientRegistration;
using DraCode.KoboldLair.Server.Auth;

namespace DraCode.KoboldLair.Server.Api;

/// <summary>
/// Service-account API keys for the person signed in (TASK-162, FEATURE-026 D6). A key is a confidential OAuth client
/// on the client-credentials grant; it acts as <c>service:&lt;name&gt;</c> (FEATURE-019 D14). Decided by the owner
/// (2026-11-22): any signed-in user may create keys, and a key gets a fixed set of permissions
/// (<see cref="KeyPermissions"/>) narrowed to its creator's, so it never holds more than they do. Owner-scoped through
/// the owner-or-admin rule (<c>user.CanAccess</c>): a caller sees and revokes their own keys (another owner's reads as 404);
/// <c>view_all</c> sees all with <c>scope=all</c>, and revoking another's takes <c>manage_users</c> (TASK-365). A key
/// cannot create keys, and one revoked takes along those it created when it still could. The secret is returned once, by the create call.
/// </summary>
public static class KeysEndpoints
{
    /// <summary>The permissions a key is given, before narrowing to the creator's (FEATURE-019 D15 vocabulary).</summary>
    public static readonly string[] KeyPermissions =
        [KoboldLairPermissionChecker.ViewOwn, KoboldLairPermissionChecker.ManageProjects, KoboldLairPermissionChecker.ExecuteAgents];

    public sealed record CreateKeyDto(string? Name);

    public static RouteGroupBuilder MapKeyEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/keys", async (string? scope, ICurrentUser user, ServiceKeyRegistry registry, IOAuthClientStore clients) =>
        {
            var all = user.SeesEverything(KoboldLairPermissionChecker.ViewAll) && scope == "all";
            var caller = user.Subject;
            if (!all && caller is null) return Results.Ok(Array.Empty<object>());
            var keys = await registry.ListAsync(all ? null : caller);
            var views = new List<object>();
            foreach (var key in keys)
            {
                var client = await clients.GetByClientIdAsync(key.ClientId);
                views.Add(View(key, client));
            }
            return Results.Ok(views);
        });

        api.MapPost("/keys", async (CreateKeyDto dto, ICurrentUser user, ServiceKeyRegistry registry, OAuthClientNames clientNames,
            OAuthServer server, IOAuthClientStore clients, ILoggerFactory loggers) =>
        {
            var caller = user.Subject;
            if (caller is null) return Results.Forbid();
            // Its keys would be nobody's: its owner does not see them, and they would outlive it (TASK-365)
            if (caller.StartsWith(ServiceAccounts.SubjectPrefix, StringComparison.Ordinal))
                return Results.Json(new { error = "An API key cannot create API keys; sign in to create one." }, statusCode: 403);
            var name = (dto.Name ?? "").Trim();
            if (name.Length is 0 or > 100 || name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
                return Results.BadRequest(new { error = "A key needs a name of 1-100 characters without spaces, e.g. my-ci-runner." });
            // Every client's name counts, not only keys recorded here: one registered before owners were recorded would
            // otherwise lend its service:<name> identity, and its projects, to the new key (TASK-194)
            bool taken;
            try
            {
                taken = await registry.NameTakenAsync(name) || await clientNames.ExistsAsync(name);
            }
            catch (Exception ex)
            {
                loggers.CreateLogger("Keys").LogError(ex, "Could not check whether API key name {Name} is taken", name);
                return Results.Problem("Could not check whether the name is taken; no key was created.", statusCode: 503);
            }
            if (taken)
                return Results.Conflict(new { error = $"A key or client named '{name}' already exists. A key acts as service:<name>, so names must be unique." });

            var scopes = KeyPermissions.Where(p => user.Permissions.Contains("*") || user.Permissions.Contains(p)).ToList();
            if (scopes.Count == 0)
                return Results.BadRequest(new { error = "You have none of the permissions a key is given, so a key could do nothing." });

            ClientRegistrationResponse r;
            try
            {
                r = await server.ClientRegistration.RegisterAsync(new ClientRegistrationRequest
                {
                    Name = name,
                    ClientType = OAuthClientType.Confidential,
                    AllowedGrantTypes = [OAuthGrantTypes.ClientCredentials],
                    AllowedScopes = scopes
                });
            }
            catch (OAuthServerException ex) { return Results.BadRequest(new { error = ex.ErrorDescription ?? ex.ErrorCode }); }

            var key = new ServiceKey(r.ClientId, caller, name, r.CreatedAt);
            try
            {
                await registry.AddAsync(key);
            }
            catch (Exception ex)
            {
                // Not recorded, it would be listed for nobody and so never revoked: it goes again (TASK-365)
                loggers.CreateLogger("Keys").LogError(ex, "Could not record the owner of API key {Name}; removing its client", name);
                if (await clients.GetByClientIdAsync(r.ClientId) is { } unrecorded)
                    await clients.DeleteAsync(unrecorded);
                return Results.Problem("Could not record the key; no key was created.", statusCode: 503);
            }
            return Results.Json(new
            {
                clientId = r.ClientId,
                clientSecret = r.ClientSecret, // returned this once; the store keeps only its hash
                name,
                ownerId = caller,
                scopes,
                createdAt = r.CreatedAt,
                disabled = false
            }, statusCode: 201);
        });

        api.MapPost("/keys/{clientId}/revoke", async (string clientId, ICurrentUser user, ServiceKeyRegistry registry, IOAuthClientStore clients) =>
        {
            var key = await registry.GetAsync(clientId);
            if (key is null || !user.CanAccess(key.OwnerId, KoboldLairPermissionChecker.ManageUsers))
                return key is not null && user.CanAccess(key.OwnerId, KoboldLairPermissionChecker.ViewAll)
                    ? Results.Json(new { error = "Revoking another person's key takes the manage_users permission." }, statusCode: 403)
                    : Results.NotFound();
            var client = await clients.GetByClientIdAsync(clientId);
            if (client is null) return Results.NotFound();
            await DisableAsync(client, clients);
            // Keys it created before TASK-365, and theirs
            var names = new Queue<string>([key.Name]);
            var seen = new HashSet<string>(StringComparer.Ordinal) { key.ClientId };
            while (names.TryDequeue(out var name))
                foreach (var created in await registry.ListAsync(ServiceAccounts.SubjectPrefix + name))
                    if (seen.Add(created.ClientId) && await clients.GetByClientIdAsync(created.ClientId) is { } child)
                    {
                        await DisableAsync(child, clients);
                        names.Enqueue(created.Name);
                    }
            return Results.Ok(View(key, client));
        });

        return api;
    }

    private static async Task DisableAsync(OAuthClient client, IOAuthClientStore clients)
    {
        if (!client.IsEnabled) return;
        client.IsEnabled = false;
        await clients.UpdateAsync(client);
    }

    private static object View(ServiceKey key, OAuthClient? client) => new
    {
        clientId = key.ClientId,
        name = key.Name,
        ownerId = key.OwnerId,
        scopes = client?.AllowedScopes ?? new List<string>(),
        createdAt = key.CreatedAt,
        disabled = client is null || !client.IsEnabled
    };
}
