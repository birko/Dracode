using System.Security.Cryptography;
using System.Text.Json;
using Birko.AI;
using DraCode.KoboldLair.Data.Entities;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Security;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Services
{
    /// <summary>
    /// Service for managing provider configuration.
    ///
    /// Two backing modes (chosen by the constructor):
    /// <list type="bullet">
    ///   <item><b>DB-backed</b> (TASK-073) — when a <see cref="SqlProviderConfigRepository"/> + <see cref="ProviderKeyProtection"/>
    ///   are supplied: providers, their switchable models, and agent→provider/model assignments live in the
    ///   database (API keys encrypted at rest). <see cref="InitializeAsync"/> imports the legacy
    ///   appsettings/user-settings/env config once into an empty DB, then the DB is the source of truth and
    ///   env vars are ignored. Edits persist to the DB and refresh the in-memory cache (runtime reload).</item>
    ///   <item><b>Legacy</b> — when no repo is supplied: providers come from <c>appsettings.json</c>, agent
    ///   assignments from <c>user-settings.json</c>, and API keys from environment variables (original behaviour).</item>
    /// </list>
    /// The public API is identical in both modes, so callers (factories, Drake) are unaffected.
    /// </summary>
    public class ProviderConfigurationService
    {
        private readonly ILogger<ProviderConfigurationService> _logger;
        private readonly KoboldLairConfiguration _config;
        private readonly string _userSettingsPath;
        private readonly SqlProviderConfigRepository? _repo;
        private readonly ProviderKeyProtection? _cipher;
        private readonly bool _dbMode;

        private List<ProviderConfig> _providers;
        private UserSettings _userSettings;
        // DB mode only: provider name → encrypted API key (decrypted on demand in ResolveApiKey).
        private Dictionary<string, string?> _apiKeyCiphertext = new(StringComparer.OrdinalIgnoreCase);
        // DB mode only: the default provider, stored as a reserved agent-setting row (the authoritative source — no appsettings fallback).
        private string? _defaultProviderDb;
        private const string DefaultProviderKey = "__default__";
        private readonly object _lock = new();

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        public ProviderConfigurationService(
            ILogger<ProviderConfigurationService> logger,
            IOptions<KoboldLairConfiguration> config,
            string userSettingsPath = "./user-settings.json",
            SqlProviderConfigRepository? repo = null,
            ProviderKeyProtection? cipher = null)
        {
            _logger = logger;
            _config = config.Value;
            _userSettingsPath = userSettingsPath;
            _repo = repo;
            _cipher = cipher;
            _dbMode = repo != null && cipher != null;
            _userSettings = new UserSettings();

            if (_dbMode)
            {
                // Cache is filled by InitializeAsync (no IO in the ctor).
                _providers = new List<ProviderConfig>();
            }
            else
            {
                _providers = _config.Providers;
                LogConfiguration();
                LoadUserSettings();
            }
        }

        /// <summary>
        /// DB mode: resolve the master key, import legacy config into an empty DB once, then load the cache.
        /// No-op in legacy mode (the ctor already loaded everything). Call once at startup.
        /// </summary>
        public async Task InitializeAsync(CancellationToken ct = default)
        {
            if (!_dbMode) return;

            await _cipher!.InitializeAsync(ct);
            if (_cipher.UsesPassphrase)
                _logger.LogWarning("The provider-config master key is a passphrase. Use a base64 string of 32 random bytes or more (a new key id under KoboldLair:ProviderConfig:MasterKeyId, the old one kept under PreviousMasterKeys until the next start)");

            if (await _repo!.IsEmptyAsync())
            {
                _logger.LogInformation("Provider config DB is empty — importing appsettings + user-settings + env keys (one-time)");
                await ImportLegacyConfigAsync();
            }

            await MigrateStoredKeysAsync();

            await ReloadCacheAsync();
            LogConfiguration();
            LogUserSettings();
        }

        private void LogConfiguration()
        {
            _logger.LogInformation("========================================");
            _logger.LogInformation("Provider Configuration ({Mode})", _dbMode ? "database" : "appsettings");
            _logger.LogInformation("========================================");
            _logger.LogInformation("Default Provider: {Default}", EffectiveDefault() is { Length: > 0 } name ? name : "(none)");
            _logger.LogInformation("Providers ({Count}):", _providers.Count);
            foreach (var provider in _providers)
            {
                var status = provider.IsEnabled ? "enabled" : "disabled";
                _logger.LogInformation("  - {Name}: {Status}, model={Model}",
                    provider.Name, status, provider.DefaultModel);
            }
            _logger.LogInformation("========================================");
        }

        /// <summary>
        /// Gets all available (enabled) providers
        /// </summary>
        public List<ProviderConfig> GetAvailableProviders()
        {
            lock (_lock)
            {
                return _providers.Where(p => p.IsEnabled).ToList();
            }
        }

        /// <summary>
        /// Gets all providers regardless of enabled status
        /// </summary>
        public List<ProviderConfig> GetAllProviders()
        {
            lock (_lock)
            {
                return _providers.ToList();
            }
        }

        /// <summary>
        /// Gets providers compatible with a specific agent type
        /// </summary>
        public List<ProviderConfig> GetProvidersForAgent(string agentType)
        {
            lock (_lock)
            {
                var type = agentType.ToLowerInvariant();
                return _providers
                    .Where(p => p.IsEnabled &&
                           (p.CompatibleAgents.Contains(type) ||
                            p.CompatibleAgents.Contains("all")))
                    .ToList();
            }
        }

        /// <summary>
        /// Gets the configured provider name for an agent type
        /// </summary>
        public string GetProviderForAgent(string agentType)
        {
            lock (_lock)
            {
                var userProvider = agentType.ToLowerInvariant() switch
                {
                    "dragon" => _userSettings.DragonProvider,
                    "wyvern" => _userSettings.WyvernProvider,
                    "wyrm" => _userSettings.WyrmProvider,
                    "kobold" => _userSettings.KoboldProvider,
                    _ => null
                };

                return userProvider ?? EffectiveDefault();
            }
        }

        /// <summary>
        /// Gets the configured provider name for a specific Kobold agent type.
        /// Resolution precedence:
        /// 1. KoboldAgentTypeSettings[agentType] (if matching entry exists)
        /// 2. KoboldProvider (global Kobold fallback)
        /// 3. DefaultProvider (system default)
        /// </summary>
        public string GetProviderForKoboldAgentType(string agentType)
        {
            lock (_lock)
            {
                var agentTypeSetting = _userSettings.KoboldAgentTypeSettings
                    .FirstOrDefault(s => s.AgentType.Equals(agentType, StringComparison.OrdinalIgnoreCase));

                if (agentTypeSetting?.Provider != null)
                {
                    return agentTypeSetting.Provider;
                }

                return _userSettings.KoboldProvider ?? EffectiveDefault();
            }
        }

        /// <summary>
        /// The key under which every provider config this service returns carries the provider's configured name (e.g.
        /// "lan2"), as opposed to its factory type ("vllm"), so usage records and rate limits can name it (TASK-193).
        /// </summary>
        public const string ConfiguredNameKey = "koboldlair.providerName";

        /// <summary>
        /// Gets the provider configuration and agent options for a specific Kobold agent type.
        /// Resolution precedence:
        /// 1. KoboldAgentTypeSettings[agentType] (if matching entry exists)
        /// 2. KoboldProvider/KoboldModel (global Kobold fallback)
        /// 3. DefaultProvider (system default)
        /// </summary>
        public (string provider, Dictionary<string, string> config, AgentOptions options) GetProviderSettingsForKoboldAgentType(
            string agentType,
            string? workingDirectory = null)
        {
            lock (_lock)
            {
                var providerName = GetProviderForKoboldAgentType(agentType);
                var providerConfig = ResolveConfiguredProvider(providerName, $"Kobold agent type '{agentType}'", out var fellBack);

                var config = new Dictionary<string, string>(providerConfig.Configuration);

                var agentTypeSetting = _userSettings.KoboldAgentTypeSettings
                    .FirstOrDefault(s => s.AgentType.Equals(agentType, StringComparison.OrdinalIgnoreCase));

                // A model chosen for a provider that is gone means nothing to the fallback provider
                // Nor does the Kobolds' model mean anything to another provider the type names (TASK-383)
                var modelOverride = fellBack ? null : agentTypeSetting?.Model
                    ?? (providerName == GetProviderForAgent("kobold") ? _userSettings.KoboldModel : null);
                config["model"] = modelOverride ?? providerConfig.DefaultModel;

                ApplyApiKey(providerConfig, config);
                ApplyContextWindow(providerConfig, config);

                config[ConfiguredNameKey] = providerConfig.Name;

                var options = new AgentOptions
                {
                    WorkingDirectory = workingDirectory ?? "./workspace",
                    Verbose = false
                };

                return (providerConfig.Type, config, options);
            }
        }

        /// <summary>
        /// Resolves a specific provider (by name) to its factory <em>type</em> + config (decrypted API key,
        /// default model, base url). Use when a provider name is chosen explicitly; a provider's name (e.g.
        /// "pi-zai") is a user-facing label and can differ from its factory type (e.g. "zai").
        /// A disabled provider gives way to the default one (TASK-382), and <paramref name="model"/>, chosen for the named
        /// provider, is dropped with it.
        /// </summary>
        public (string provider, Dictionary<string, string> config, AgentOptions options) GetProviderSettingsByName(
            string providerName, string? workingDirectory = null, string? model = null)
        {
            lock (_lock)
            {
                if (!_providers.Any(p => p.Name == providerName))
                    throw new InvalidOperationException($"Provider '{providerName}' not found");
                var providerConfig = ResolveConfiguredProvider(providerName, "a project or a run", out var fellBack);

                var config = new Dictionary<string, string>(providerConfig.Configuration);
                config["model"] = fellBack || string.IsNullOrWhiteSpace(model) ? providerConfig.DefaultModel : model;
                ApplyApiKey(providerConfig, config);
                ApplyContextWindow(providerConfig, config);
                config[ConfiguredNameKey] = providerConfig.Name;

                var options = new AgentOptions { WorkingDirectory = workingDirectory ?? "./workspace", Verbose = false };
                return (providerConfig.Type, config, options);
            }
        }

        /// <summary>
        /// The enabled provider a person's choice names, in any case (TASK-383); its <see cref="ProviderConfig.Name"/> is what
        /// is stored. Callers hold <see cref="_lock"/>.
        /// </summary>
        private ProviderConfig ChosenProvider(string name)
        {
            var provider = _providers.FirstOrDefault(p => p.Name == name)
                ?? _providers.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Provider '{name}' not found");
            return provider.IsEnabled ? provider : throw new ArgumentException($"Provider '{provider.Name}' is not enabled");
        }

        private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>
        /// Sets the provider for a specific Kobold agent type (persisted to DB or user-settings.json). No provider means the
        /// Kobolds' one, with <paramref name="model"/> when given; neither removes the override.
        /// </summary>
        public void SetProviderForKoboldAgentType(string agentType, string? provider, string? model = null)
        {
            lock (_lock)
            {
                (provider, model) = (NullIfBlank(provider), NullIfBlank(model));
                if (provider != null)
                    provider = ChosenProvider(provider).Name;

                var existingEntry = _userSettings.KoboldAgentTypeSettings
                    .FirstOrDefault(s => s.AgentType.Equals(agentType, StringComparison.OrdinalIgnoreCase));

                if (provider == null && model == null)
                {
                    if (existingEntry != null)
                    {
                        _userSettings.KoboldAgentTypeSettings.Remove(existingEntry);
                        _logger.LogInformation("Removed Kobold agent type settings for {AgentType}", agentType);
                    }
                }
                else if (existingEntry != null)
                {
                    existingEntry.Provider = provider;
                    existingEntry.Model = model;
                    _logger.LogInformation("Updated Kobold agent type {AgentType} to provider={Provider}, model={Model}",
                        agentType, provider ?? "(default)", model ?? "(default)");
                }
                else
                {
                    _userSettings.KoboldAgentTypeSettings.Add(new KoboldAgentTypeProviderSettings
                    {
                        AgentType = agentType.ToLowerInvariant(),
                        Provider = provider,
                        Model = model
                    });
                    _logger.LogInformation("Set Kobold agent type {AgentType} to provider={Provider}, model={Model}",
                        agentType, provider ?? "(default)", model ?? "(default)");
                }

                PersistUserSettings();
            }
        }

        /// <summary>
        /// Gets the provider configuration and agent options for a specific agent type
        /// </summary>
        public (string provider, Dictionary<string, string> config, AgentOptions options) GetProviderSettingsForAgent(
            string agentType,
            string? workingDirectory = null)
        {
            lock (_lock)
            {
                var providerName = GetProviderForAgent(agentType);
                var providerConfig = ResolveConfiguredProvider(providerName, $"agent type '{agentType}'", out var fellBack);

                var config = new Dictionary<string, string>(providerConfig.Configuration);

                var modelOverride = fellBack ? null : agentType.ToLowerInvariant() switch
                {
                    "dragon" => _userSettings.DragonModel,
                    "wyvern" => _userSettings.WyvernModel,
                    "wyrm" => _userSettings.WyrmModel,
                    "kobold" => _userSettings.KoboldModel,
                    _ => null
                };

                config["model"] = modelOverride ?? providerConfig.DefaultModel;

                ApplyApiKey(providerConfig, config);
                ApplyContextWindow(providerConfig, config);

                config[ConfiguredNameKey] = providerConfig.Name;

                var options = new AgentOptions
                {
                    WorkingDirectory = workingDirectory ?? "./workspace",
                    Verbose = false
                };

                return (providerConfig.Type, config, options);
            }
        }

        /// <summary>
        /// The provider a setting names, or — when no provider has that name any more (deleted, renamed) or it is disabled
        /// (TASK-382) — the default provider, with a warning, so a stale setting does not take the agent down and a disabled
        /// provider is not called. Throws only when the default is missing or disabled too. Callers hold <see cref="_lock"/>.
        /// </summary>
        private ProviderConfig ResolveConfiguredProvider(string providerName, string usedFor, out bool fellBack)
        {
            fellBack = false;
            var provider = _providers.FirstOrDefault(p => p.Name == providerName);
            if (provider is { IsEnabled: true })
                return provider;

            var problem = provider == null ? "not configured" : "disabled";
            var defaultName = EffectiveDefault();
            var fallback = _providers.FirstOrDefault(p => p.Name == defaultName);
            if (fallback is not { IsEnabled: true })
                throw new InvalidOperationException(
                    $"No provider for {usedFor}: '{providerName}' is {problem}, and the default provider '{defaultName}' is " +
                    $"{(fallback == null ? "not configured" : "disabled")}. Add or enable the provider, or choose another one in the provider settings.");

            _logger.LogWarning("Provider '{Provider}' set for {UsedFor} is {Problem} — using the default provider '{Default}'",
                providerName, usedFor, problem, defaultName);
            fellBack = true;
            return fallback;
        }

        /// <summary>
        /// Deletes a provider (DB mode only) and clears every agent setting that names it, so nothing points at a
        /// provider that no longer exists. Refuses to delete the default provider. Returns the agent keys it cleared.
        /// </summary>
        public async Task<IReadOnlyList<string>> DeleteProviderAsync(string providerName)
        {
            if (!_dbMode)
                throw new InvalidOperationException("providers can only be deleted in DB mode");

            var cleared = new List<string>();
            lock (_lock)
            {
                // Names match exactly, as every lookup does: a second provider whose name differs only in case can be
                // deleted without touching the first (TASK-382)
                if (EffectiveDefault() == providerName)
                    throw new InvalidOperationException(
                        $"'{providerName}' is the default provider — choose another default before deleting it");

                bool Names(string? p) => p == providerName;
                var us = _userSettings;
                if (Names(us.DragonProvider)) { us.DragonProvider = null; us.DragonModel = null; cleared.Add("dragon"); }
                if (Names(us.WyvernProvider)) { us.WyvernProvider = null; us.WyvernModel = null; cleared.Add("wyvern"); }
                if (Names(us.WyrmProvider)) { us.WyrmProvider = null; us.WyrmModel = null; cleared.Add("wyrm"); }
                if (Names(us.KoboldProvider)) { us.KoboldProvider = null; us.KoboldModel = null; cleared.Add("kobold"); }
                foreach (var s in us.KoboldAgentTypeSettings.Where(s => Names(s.Provider)).ToList())
                {
                    us.KoboldAgentTypeSettings.Remove(s);
                    cleared.Add($"kobold:{s.AgentType}");
                }

                if (cleared.Count > 0)
                    PersistUserSettings();
            }

            await _repo!.DeleteProviderAsync(providerName);
            await ReloadCacheAsync();
            if (cleared.Count > 0)
                _logger.LogInformation("Deleted provider {Provider}; cleared the agent settings that named it: {Agents}",
                    providerName, string.Join(", ", cleared));
            return cleared;
        }

        /// <summary>
        /// Updates the provider selection for an agent type (persisted to DB or user-settings.json). No provider means the
        /// default one (TASK-383), with <paramref name="modelOverride"/> when given.
        /// </summary>
        public void SetProviderForAgent(string agentType, string? providerName, string? modelOverride = null)
        {
            lock (_lock)
            {
                (providerName, modelOverride) = (NullIfBlank(providerName), NullIfBlank(modelOverride));
                var provider = providerName == null ? null : ChosenProvider(providerName);
                providerName = provider?.Name;

                var type = agentType.ToLowerInvariant();
                if (provider != null && !provider.CompatibleAgents.Contains(type) && !provider.CompatibleAgents.Contains("all"))
                    throw new ArgumentException($"Provider '{providerName}' is not compatible with '{agentType}'");

                switch (type)
                {
                    case "dragon": _userSettings.DragonProvider = providerName; _userSettings.DragonModel = modelOverride; break;
                    case "wyvern": _userSettings.WyvernProvider = providerName; _userSettings.WyvernModel = modelOverride; break;
                    case "wyrm": _userSettings.WyrmProvider = providerName; _userSettings.WyrmModel = modelOverride; break;
                    case "kobold": _userSettings.KoboldProvider = providerName; _userSettings.KoboldModel = modelOverride; break;
                    default: throw new ArgumentException($"Unknown agent type '{agentType}'");
                }

                PersistUserSettings();
                _logger.LogInformation("Set {AgentType} provider to {Provider}", agentType, providerName ?? "(default)");
            }
        }

        /// <summary>
        /// Validates that a provider is properly configured
        /// </summary>
        public (bool isValid, string message) ValidateProvider(string providerName)
        {
            lock (_lock)
            {
                var provider = _providers.FirstOrDefault(p => p.Name == providerName);
                if (provider == null)
                    return (false, $"Provider '{providerName}' not found");

                if (!provider.IsEnabled)
                    return (false, $"Provider '{providerName}' is disabled");

                string? apiKey;
                try
                {
                    apiKey = provider.RequiresApiKey ? ResolveApiKey(provider) : null;
                }
                catch (CryptographicException)
                {
                    return (false, UnreadableKey(providerName));
                }

                if (provider.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
                {
                    return _dbMode
                        ? (false, $"API key required for '{providerName}'. Set it via the provider config (no key stored).")
                        : (false, $"API key required. Set environment variable: {string.Join(" or ", ApiKeyEnvironmentVariables(provider.Type))}");
                }

                return (true, "Provider is configured correctly");
            }
        }

        /// <summary>
        /// Gets the default provider name. In DB mode this is the authoritative DB flag (no appsettings
        /// fallback); in legacy mode it's the appsettings value.
        /// </summary>
        public string GetDefaultProvider()
        {
            lock (_lock) return EffectiveDefault();
        }

        /// <summary>The effective default provider for the current mode (no lock; callers hold <see cref="_lock"/>).</summary>
        private string EffectiveDefault() => _dbMode ? (_defaultProviderDb ?? "") : _config.DefaultProvider;

        /// <summary>
        /// Sets the default provider (DB mode only) — a reserved DB flag, not appsettings. Validates the
        /// provider exists and is enabled, persists it, and updates the cache.
        /// </summary>
        public void SetDefaultProvider(string providerName)
        {
            lock (_lock)
            {
                if (!_dbMode)
                    throw new InvalidOperationException("the default provider can only be changed in DB mode");
                var provider = _providers.FirstOrDefault(p => p.Name == providerName)
                    ?? throw new ArgumentException($"Provider '{providerName}' not found");
                if (!provider.IsEnabled)
                    throw new ArgumentException($"Provider '{providerName}' is not enabled");

                _repo!.UpsertAgentSettingAsync(DefaultProviderKey, providerName, null).GetAwaiter().GetResult();
                _defaultProviderDb = providerName;
                _logger.LogInformation("Default provider set to {Provider}", providerName);
            }
        }

        /// <summary>
        /// Gets the default agent limits
        /// </summary>
        public AgentLimits GetDefaultLimits() => _config.Limits;

        /// <summary>
        /// Gets current user settings (for API responses)
        /// </summary>
        public UserSettings GetUserSettings()
        {
            lock (_lock)
            {
                return new UserSettings
                {
                    DragonProvider = _userSettings.DragonProvider,
                    WyrmProvider = _userSettings.WyrmProvider,
                    WyvernProvider = _userSettings.WyvernProvider,
                    KoboldProvider = _userSettings.KoboldProvider,
                    DragonModel = _userSettings.DragonModel,
                    WyrmModel = _userSettings.WyrmModel,
                    WyvernModel = _userSettings.WyvernModel,
                    KoboldModel = _userSettings.KoboldModel,
                    KoboldAgentTypeSettings = _userSettings.KoboldAgentTypeSettings
                        .Select(s => new KoboldAgentTypeProviderSettings
                        {
                            AgentType = s.AgentType,
                            Provider = s.Provider,
                            Model = s.Model
                        })
                        .ToList()
                };
            }
        }

        /// <summary>
        /// Re-reads providers + agent settings from the database into the in-memory cache (DB mode only;
        /// no-op in legacy mode). The admin REST surface calls this after a repo write so the change takes
        /// effect on the next agent run without a server restart.
        /// </summary>
        public async Task ReloadAsync()
        {
            if (_dbMode) await ReloadCacheAsync();
        }

        // ---- API key resolution -----------------------------------------------------------------

        /// <summary>
        /// The chosen model's context window, when its provider knows it (TASK-327), over a provider-wide
        /// <c>contextWindow</c>: a Kobold's conversation budget is set from it (<see cref="ConversationBudget"/>).
        /// </summary>
        private static void ApplyContextWindow(ProviderConfig providerConfig, Dictionary<string, string> config)
        {
            if (config.TryGetValue("model", out var model) && model != null
                && providerConfig.ContextWindows.TryGetValue(model, out var tokens) && tokens > 0)
                config[ConversationBudget.ContextWindowKey] = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Adds the resolved API key to <paramref name="config"/> when the provider needs one.</summary>
        private void ApplyApiKey(ProviderConfig providerConfig, Dictionary<string, string> config)
        {
            if (!providerConfig.RequiresApiKey) return;
            string? apiKey;
            try
            {
                apiKey = ResolveApiKey(providerConfig);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidOperationException(UnreadableKey(providerConfig.Name), ex);
            }
            if (!string.IsNullOrWhiteSpace(apiKey))
                config["apiKey"] = apiKey;
            else if (!config.ContainsKey("apiKey") || string.IsNullOrWhiteSpace(config["apiKey"]))
                _logger.LogWarning("Provider {Provider} requires an API key but none is configured", providerConfig.Name);
        }

        private static string UnreadableKey(string providerName) =>
            $"The stored API key of '{providerName}' does not read under the server's master key. Set the key again in the provider settings.";

        /// <summary>DB mode: decrypt the stored ciphertext. Legacy: env var, then config dict.</summary>
        private string? ResolveApiKey(ProviderConfig provider)
        {
            if (_dbMode)
                return _cipher!.Decrypt(provider.Name, _apiKeyCiphertext.GetValueOrDefault(provider.Name));

            if (ApiKeyFromEnvironment(provider.Type) is { } envKey) return envKey;
            return provider.Configuration.TryGetValue("apiKey", out var k) ? k : null;
        }

        // ---- DB-mode load / import / persist -----------------------------------------------------

        private async Task ReloadCacheAsync()
        {
            var entities = WithoutDuplicates(await _repo!.GetAllProvidersAsync());
            var providers = entities.Select(MapToProviderConfig).ToList();
            // Each stored model's context window, for the Kobolds' conversation budget (TASK-327)
            foreach (var provider in providers)
                foreach (var model in await _repo.GetModelsAsync(provider.Name))
                    if (model.ContextWindow > 0)
                        provider.ContextWindows[model.ModelId] = model.ContextWindow;
            var ciphertext = entities.ToDictionary(e => e.Name, e => e.ApiKeyCiphertext, StringComparer.OrdinalIgnoreCase);
            var rows = await _repo.GetAgentSettingsAsync();
            var settings = MapUserSettings(rows);
            var dbDefault = rows.FirstOrDefault(r => r.AgentKey == DefaultProviderKey)?.Provider;

            lock (_lock)
            {
                _providers = providers;
                _apiKeyCiphertext = ciphertext;
                _userSettings = settings;
                _defaultProviderDb = dbDefault;
            }
        }

        /// <summary>
        /// One row for each name in any case (TASK-382): the oldest. A second one, which the REST surface refuses to create,
        /// is logged and left out rather than stop the reload, and with it the server's start.
        /// </summary>
        private List<ProviderConfigEntity> WithoutDuplicates(List<ProviderConfigEntity> entities)
        {
            var kept = new List<ProviderConfigEntity>();
            foreach (var same in entities.GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                var ordered = same.OrderBy(e => e.CreatedAt).ToList();
                kept.Add(ordered[0]);
                foreach (var extra in ordered.Skip(1))
                    _logger.LogError("Provider {Duplicate} has the same name as {Provider} in another case and is ignored. Delete one of them in the provider settings",
                        extra.Name, ordered[0].Name);
            }
            return kept;
        }

        /// <summary>
        /// Re-encrypts every stored key not under the current master key id (TASK-130): a key in TASK-073's format, or
        /// one under a previous master. A key that does not read is logged and left as it is.
        /// </summary>
        private async Task MigrateStoredKeysAsync()
        {
            var migrated = 0;
            foreach (var entity in await _repo!.GetAllProvidersAsync())
            {
                var superseded = _cipher!.IsUnderSupersededMaster(entity.Name, entity.ApiKeyCiphertext);
                if (superseded)
                    _logger.LogWarning("The API key of provider {Provider} was stored under the text of the master key's placeholder, which is no secret (TASK-367). It is re-encrypted now; replace the key at the provider if anyone else could read the database", entity.Name);
                if (!superseded && !_cipher.NeedsMigration(entity.ApiKeyCiphertext)) continue;
                try
                {
                    await _repo.SetApiKeyCiphertextAsync(entity.Name, _cipher.Migrate(entity.Name, entity.ApiKeyCiphertext));
                    migrated++;
                }
                catch (CryptographicException)
                {
                    _logger.LogError("The stored API key of provider {Provider} does not read under any configured master key; left as it is. Set it again, or add the master it was stored under to KoboldLair:ProviderConfig:PreviousMasterKeys", entity.Name);
                }
            }
            if (migrated > 0)
                _logger.LogInformation("Re-encrypted {Count} stored provider API key(s) under master key id {KeyId}", migrated, _cipher!.CurrentKeyId);
        }

        private async Task ImportLegacyConfigAsync()
        {
            foreach (var cfg in _config.Providers)
            {
                await _repo!.UpsertProviderAsync(MapToEntity(cfg));
                if (!string.IsNullOrWhiteSpace(cfg.DefaultModel))
                    await _repo.UpsertModelAsync(new ProviderModelEntity
                    {
                        ProviderName = cfg.Name, ModelId = cfg.DefaultModel, SortOrder = 0,
                        ContextWindow = cfg.ContextWindows.GetValueOrDefault(cfg.DefaultModel)
                    });
            }

            var fileSettings = TryReadUserSettingsFile(_userSettingsPath);
            if (fileSettings != null)
                await PersistUserSettingsToDbAsync(fileSettings);

            // The configured default comes along (TASK-382); without it every agent with no assignment had no provider
            if (string.IsNullOrWhiteSpace(_config.DefaultProvider)) return;
            if (_config.Providers.FirstOrDefault(p => p.Name == _config.DefaultProvider) is { IsEnabled: true })
                await _repo!.UpsertAgentSettingAsync(DefaultProviderKey, _config.DefaultProvider, null);
            else
                _logger.LogWarning("The default provider {Default} is not an enabled provider of the configuration, so it was not imported. Set a default in the provider settings",
                    _config.DefaultProvider);
        }

        private ProviderConfigEntity MapToEntity(ProviderConfig cfg)
        {
            var config = new Dictionary<string, string>(cfg.Configuration);
            config.TryGetValue("apiKey", out var keyFromCfg);
            config.Remove("apiKey");

            var envKey = cfg.RequiresApiKey
                ? ApiKeyFromEnvironment(cfg.Type)
                : null;
            var plainKey = !string.IsNullOrWhiteSpace(keyFromCfg) ? keyFromCfg
                : (!string.IsNullOrWhiteSpace(envKey) ? envKey : null);

            return new ProviderConfigEntity
            {
                Name = cfg.Name,
                DisplayName = cfg.DisplayName,
                Type = cfg.Type,
                Enabled = cfg.IsEnabled,
                BaseUrl = config.GetValueOrDefault("baseUrl") ?? config.GetValueOrDefault("endpoint"),
                RequiresApiKey = cfg.RequiresApiKey,
                DefaultModel = cfg.DefaultModel,
                CompatibleAgentsJson = JsonSerializer.Serialize(cfg.CompatibleAgents, JsonOpts),
                ConfigurationJson = JsonSerializer.Serialize(config, JsonOpts),
                ApiKeyCiphertext = plainKey != null ? _cipher!.Encrypt(cfg.Name, plainKey) : null
            };
        }

        private static ProviderConfig MapToProviderConfig(ProviderConfigEntity e) => new()
        {
            Name = e.Name,
            DisplayName = e.DisplayName ?? "",
            Type = e.Type,
            DefaultModel = e.DefaultModel ?? "",
            IsEnabled = e.Enabled,
            RequiresApiKey = e.RequiresApiKey,
            CompatibleAgents = SafeDeserialize<List<string>>(e.CompatibleAgentsJson) ?? new(),
            Configuration = SafeDeserialize<Dictionary<string, string>>(e.ConfigurationJson) ?? new()
        };

        private static UserSettings MapUserSettings(IEnumerable<AgentProviderSettingEntity> rows)
        {
            var us = new UserSettings();
            foreach (var r in rows)
            {
                switch (r.AgentKey)
                {
                    case "dragon": us.DragonProvider = r.Provider; us.DragonModel = r.Model; break;
                    case "wyvern": us.WyvernProvider = r.Provider; us.WyvernModel = r.Model; break;
                    case "wyrm": us.WyrmProvider = r.Provider; us.WyrmModel = r.Model; break;
                    case "kobold": us.KoboldProvider = r.Provider; us.KoboldModel = r.Model; break;
                    default:
                        if (r.AgentKey.StartsWith("kobold:", StringComparison.Ordinal))
                            us.KoboldAgentTypeSettings.Add(new KoboldAgentTypeProviderSettings
                            {
                                AgentType = r.AgentKey["kobold:".Length..],
                                Provider = r.Provider,
                                Model = r.Model
                            });
                        break;
                }
            }
            return us;
        }

        private async Task PersistUserSettingsToDbAsync(UserSettings us)
        {
            await _repo!.UpsertAgentSettingAsync("dragon", us.DragonProvider, us.DragonModel);
            await _repo.UpsertAgentSettingAsync("wyvern", us.WyvernProvider, us.WyvernModel);
            await _repo.UpsertAgentSettingAsync("wyrm", us.WyrmProvider, us.WyrmModel);
            await _repo.UpsertAgentSettingAsync("kobold", us.KoboldProvider, us.KoboldModel);

            var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in us.KoboldAgentTypeSettings)
            {
                var key = $"kobold:{s.AgentType.ToLowerInvariant()}";
                desired.Add(key);
                await _repo.UpsertAgentSettingAsync(key, s.Provider, s.Model);
            }

            // Reconcile: drop kobold:* rows no longer present in the current settings.
            foreach (var existing in await _repo.GetAgentSettingsAsync())
                if (existing.AgentKey.StartsWith("kobold:", StringComparison.Ordinal) && !desired.Contains(existing.AgentKey))
                    await _repo.DeleteAgentSettingAsync(existing.AgentKey);
        }

        /// <summary>Persists the current <see cref="_userSettings"/> to the active backing store.</summary>
        private void PersistUserSettings()
        {
            if (_dbMode)
                PersistUserSettingsToDbAsync(_userSettings).GetAwaiter().GetResult();
            else
                SaveUserSettings();
        }

        // ---- legacy file load/save ---------------------------------------------------------------

        private void LoadUserSettings()
        {
            var settings = TryReadUserSettingsFile(_userSettingsPath);
            if (settings != null)
            {
                _userSettings = settings;
                _logger.LogInformation("Loaded user settings from {Path}", _userSettingsPath);
                LogUserSettings();
            }
        }

        private UserSettings? TryReadUserSettingsFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    return JsonSerializer.Deserialize<UserSettings>(json, JsonOpts);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load user settings from {Path}", path);
            }
            return null;
        }

        private void LogUserSettings()
        {
            _logger.LogInformation("User agent assignments:");
            _logger.LogInformation("  Dragon: {Provider}", _userSettings.DragonProvider ?? "(default)");
            _logger.LogInformation("  Wyrm: {Provider}", _userSettings.WyrmProvider ?? "(default)");
            _logger.LogInformation("  Wyvern: {Provider}", _userSettings.WyvernProvider ?? "(default)");
            _logger.LogInformation("  Kobold: {Provider}", _userSettings.KoboldProvider ?? "(default)");

            if (_userSettings.KoboldAgentTypeSettings.Count > 0)
            {
                _logger.LogInformation("  Kobold agent type overrides ({Count}):", _userSettings.KoboldAgentTypeSettings.Count);
                foreach (var setting in _userSettings.KoboldAgentTypeSettings)
                {
                    _logger.LogInformation("    - {AgentType}: provider={Provider}, model={Model}",
                        setting.AgentType, setting.Provider ?? "(default)", setting.Model ?? "(default)");
                }
            }
        }

        private void SaveUserSettings()
        {
            try
            {
                var json = JsonSerializer.Serialize(_userSettings, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                File.WriteAllText(_userSettingsPath, json);
                _logger.LogInformation("Saved user settings to {Path}", _userSettingsPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save user settings");
            }
        }

        private static T? SafeDeserialize<T>(string json)
        {
            try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
            catch { return default; }
        }

        private static string? ApiKeyFromEnvironment(string providerType) =>
            ApiKeyEnvironmentVariables(providerType)
                .Select(Environment.GetEnvironmentVariable)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        /// <summary>The environment variables a provider type's key is read from, the first one set winning.</summary>
        private static string[] ApiKeyEnvironmentVariables(string providerType)
        {
            return providerType.ToLowerInvariant() switch
            {
                "openai" => ["OPENAI_API_KEY"],
                "claude" => ["ANTHROPIC_API_KEY"],
                "gemini" => ["GOOGLE_API_KEY"],
                "azureopenai" => ["AZURE_OPENAI_API_KEY"],
                "githubcopilot" => ["GITHUB_COPILOT_TOKEN"],
                "llamacpp" => ["LLAMACPP_API_KEY"],
                "vllm" => ["VLLM_API_KEY"],
                "zai" => ["ZAI_API_KEY", "ZHIPU_API_KEY"],
                _ => [$"{providerType.ToUpperInvariant()}_API_KEY"]
            };
        }
    }
}
