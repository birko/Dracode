using DraCode.KoboldLair.Security;

namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// The master keys of the stored provider keys, from configuration (TASK-073, TASK-130). A value written
/// <c>${ENV_VAR}</c>, as the example settings have it, is that variable's (TASK-367): it used to be taken as the key itself.
/// </summary>
public static class ProviderMasterKeys
{
    public const string Setting = "KoboldLair:ProviderConfig:MasterKey";

    /// <summary>The current master: the setting, or <c>KOBOLDLAIR_MASTER_KEY</c>; null or empty when there is none.</summary>
    /// <exception cref="InvalidOperationException">The setting names an environment variable that is not set.</exception>
    public static string? Current(IConfiguration configuration) =>
        configuration[Setting] is { } value ? Expand(Setting, value) : Environment.GetEnvironmentVariable("KOBOLDLAIR_MASTER_KEY");

    /// <summary>The protection over the current master and <c>PreviousMasterKeys</c> { id: master }.</summary>
    public static ProviderKeyProtection Protection(IConfiguration configuration)
    {
        var currentId = configuration["KoboldLair:ProviderConfig:MasterKeyId"] is { Length: > 0 } id ? id : ProviderKeyProtection.DefaultKeyId;
        var masters = configuration.GetSection("KoboldLair:ProviderConfig:PreviousMasterKeys").GetChildren()
            .Where(c => !string.IsNullOrEmpty(c.Value))
            .ToDictionary(c => c.Key, c => Expand(c.Path, c.Value!), StringComparer.Ordinal);
        masters[currentId] = Current(configuration) ?? "";
        // Keys stored while the placeholder itself was the master are read once more, to be re-encrypted
        var placeholder = configuration[Setting] is { } value && VariableOf(value) != null ? value : null;
        return ProviderKeyProtection.FromMasters(currentId, masters, placeholder);
    }

    private static string Expand(string setting, string value) => VariableOf(value) is not { } variable
        ? value
        : Environment.GetEnvironmentVariable(variable) is { Length: > 0 } expanded
            ? expanded
            : throw new InvalidOperationException(
                $"{setting} is '{value}', but the environment variable {variable} is not set. Set it, or remove the setting to run without stored provider keys.");

    private static string? VariableOf(string value)
    {
        var text = value.Trim();
        return text.StartsWith("${", StringComparison.Ordinal) && text.EndsWith('}') ? text[2..^1] : null;
    }
}
