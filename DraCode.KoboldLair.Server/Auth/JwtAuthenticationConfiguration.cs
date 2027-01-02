namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// JWT authentication configuration for KoboldLair WebSocket server.
/// Mapped from "Authentication:Jwt" in appsettings.json.
/// </summary>
public class JwtAuthenticationConfiguration
{
    /// <summary>
    /// Whether JWT authentication is enabled (default: false for backward compatibility)
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// HMAC-SHA256 secret for signing JWTs. Minimum 32 characters.
    /// Supports environment variable expansion: "${KOBOLDLAIR_JWT_SECRET}"
    /// </summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>
    /// JWT issuer claim
    /// </summary>
    public string Issuer { get; set; } = "KoboldLair";

    /// <summary>
    /// JWT audience claim
    /// </summary>
    public string Audience { get; set; } = "KoboldLair";

    /// <summary>
    /// What to say at startup when a configuration still sets the lifetimes that were here (TASK-401), which never had an
    /// effect: the OAuth server issues every token, for its own lifetimes. Null when it sets neither.
    /// </summary>
    public static string? IgnoredLifetimes(IConfiguration configuration)
    {
        var ignored = new[] { "Authentication:Jwt:ExpirationMinutes", "Authentication:Jwt:RefreshExpirationDays" }
            .Where(key => configuration[key] != null).ToList();
        return ignored.Count == 0 ? null
            : $"{string.Join(" and ", ignored)} {(ignored.Count == 1 ? "has" : "have")} no effect. Set " +
              "Authentication:OAuth:AccessTokenLifetimeSeconds and Authentication:OAuth:RefreshTokenLifetimeSeconds instead.";
    }

    /// <summary>
    /// Resolves the secret, expanding environment variables if needed.
    /// </summary>
    public string ResolveSecret()
    {
        if (string.IsNullOrEmpty(Secret)) return string.Empty;

        // Expand ${ENV_VAR} patterns
        if (Secret.StartsWith("${") && Secret.EndsWith("}"))
        {
            var envVar = Secret[2..^1];
            return Environment.GetEnvironmentVariable(envVar) ?? string.Empty;
        }

        return Secret;
    }
}
