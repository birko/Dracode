using System.Security.Cryptography;
using System.Text;
using Birko.Security.Encryption;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Security;
using DraCode.KoboldLair.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// DB-backed <see cref="ProviderConfigurationService"/> coverage (TASK-073): one-time import from
/// appsettings/user-settings/env, API keys encrypted at rest + decrypted on read, the DB as the sole
/// runtime authority (env ignored after import), and edits persisting across a fresh service on the same DB.
/// </summary>
public class ProviderConfigurationServiceDbTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private string _userSettingsPath = null!;

    public Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"dracode_provsvc_{Guid.NewGuid():N}.db");
        _userSettingsPath = Path.Combine(Path.GetTempPath(), $"dracode_usersettings_{Guid.NewGuid():N}.json");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { File.Delete(_dbPath); } catch { }
        try { File.Delete(_userSettingsPath); } catch { }
        return Task.CompletedTask;
    }

    private static KoboldLairConfiguration Config() => new()
    {
        DefaultProvider = "claude",
        Providers = new()
        {
            new ProviderConfig
            {
                Name = "claude", Type = "claude", DisplayName = "Claude", DefaultModel = "claude-sonnet-4-6",
                IsEnabled = true, RequiresApiKey = true, CompatibleAgents = new() { "all" },
                Configuration = new() { ["apiKey"] = "cfg-claude-key" }
            },
            new ProviderConfig
            {
                Name = "testprov", Type = "testprov", DefaultModel = "m1",
                IsEnabled = true, RequiresApiKey = true, CompatibleAgents = new() { "all" },
                Configuration = new()
            }
        }
    };

    private Task<ProviderConfigurationService> NewServiceAsync(KoboldLairConfiguration cfg) =>
        NewServiceAsync(cfg, ProviderKeyProtection.FromMasters("k1", new Dictionary<string, string> { ["k1"] = "unit-test-master-key" }));

    private async Task<ProviderConfigurationService> NewServiceAsync(KoboldLairConfiguration cfg, ProviderKeyProtection cipher)
    {
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        var svc = new ProviderConfigurationService(
            NullLogger<ProviderConfigurationService>.Instance,
            Options.Create(cfg),
            _userSettingsPath,
            repo,
            cipher);
        await svc.InitializeAsync();
        return svc;
    }

    [Fact]
    public async Task Import_encrypts_key_at_rest_and_decrypts_on_read()
    {
        var svc = await NewServiceAsync(Config());
        svc.SetDefaultProvider("claude"); // default is a DB flag (no appsettings fallback)

        // Resolve the default-provider (claude) settings → the decrypted key is handed to the provider.
        var (_, config, _) = svc.GetProviderSettingsForAgent("dragon");
        config["apiKey"].Should().Be("cfg-claude-key");

        // …but the DB row stores ciphertext, never the plaintext.
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        var row = await repo.GetProviderAsync("claude");
        row!.ApiKeyCiphertext.Should().NotBeNullOrEmpty();
        row.ApiKeyCiphertext.Should().NotBe("cfg-claude-key");
    }

    [Fact]
    public async Task A_key_stored_in_the_old_format_is_re_encrypted_at_startup()
    {
        await NewServiceAsync(Config());
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        // as TASK-073's ProviderKeyCipher stored it: AES-GCM under SHA-256 of the master
        var legacy = new AesEncryptionProvider().EncryptString("sk-legacy",
            SHA256.HashData(Encoding.UTF8.GetBytes("unit-test-master-key")));
        await repo.SetApiKeyCiphertextAsync("claude", legacy);

        var svc = await NewServiceAsync(Config());

        var row = await repo.GetProviderAsync("claude");
        row!.ApiKeyCiphertext.Should().StartWith("bfc1:k1:", "the stored key was migrated to the versioned format");
        svc.SetDefaultProvider("claude");
        svc.GetProviderSettingsForAgent("dragon").Item2["apiKey"].Should().Be("sk-legacy");
    }

    [Fact]
    public async Task Rotating_the_master_re_encrypts_every_stored_key_under_the_new_id()
    {
        var oldMaster = FieldCipher.GenerateMasterSecret();
        var newMaster = FieldCipher.GenerateMasterSecret();
        await NewServiceAsync(Config(), ProviderKeyProtection.FromMasters("k1", new Dictionary<string, string> { ["k1"] = oldMaster }));
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        (await repo.GetProviderAsync("claude"))!.ApiKeyCiphertext.Should().StartWith("bfc1:k1:");

        var svc = await NewServiceAsync(Config(),
            ProviderKeyProtection.FromMasters("k2", new Dictionary<string, string> { ["k2"] = newMaster, ["k1"] = oldMaster }));

        (await repo.GetProviderAsync("claude"))!.ApiKeyCiphertext.Should().StartWith("bfc1:k2:");
        // the previous master is no longer needed
        var withoutK1 = await NewServiceAsync(Config(),
            ProviderKeyProtection.FromMasters("k2", new Dictionary<string, string> { ["k2"] = newMaster }));
        withoutK1.SetDefaultProvider("claude");
        withoutK1.GetProviderSettingsForAgent("dragon").Item2["apiKey"].Should().Be("cfg-claude-key");
    }

    [Fact]
    public async Task A_key_no_master_reads_is_left_as_it_is_and_startup_goes_on()
    {
        await NewServiceAsync(Config(), ProviderKeyProtection.FromMasters("k1", new Dictionary<string, string> { ["k1"] = "lost passphrase" }));
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        var before = (await repo.GetProviderAsync("claude"))!.ApiKeyCiphertext;
        var legacy = new AesEncryptionProvider().EncryptString("x", SHA256.HashData(Encoding.UTF8.GetBytes("lost passphrase")));
        await repo.SetApiKeyCiphertextAsync("testprov", legacy);

        var act = async () => await NewServiceAsync(Config(),
            ProviderKeyProtection.FromMasters("k2", new Dictionary<string, string> { ["k2"] = FieldCipher.GenerateMasterSecret() }));

        await act.Should().NotThrowAsync("one unreadable key must not stop the server; it is logged");
        (await repo.GetProviderAsync("claude"))!.ApiKeyCiphertext.Should().Be(before);
        (await repo.GetProviderAsync("testprov"))!.ApiKeyCiphertext.Should().Be(legacy);
    }

    [Fact]
    public async Task Db_is_the_runtime_authority_env_is_ignored_after_import()
    {
        Environment.SetEnvironmentVariable("TESTPROV_API_KEY", "env-at-import");
        try
        {
            var svc = await NewServiceAsync(Config());          // import reads env for testprov
            Environment.SetEnvironmentVariable("TESTPROV_API_KEY", "env-CHANGED-after-import");

            svc.SetProviderForAgent("dragon", "testprov", "m1");
            var (_, config, _) = svc.GetProviderSettingsForAgent("dragon");

            config["apiKey"].Should().Be("env-at-import",
                "the key is read from the DB (seeded once), not from the env var at runtime");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TESTPROV_API_KEY", null);
        }
    }

    [Fact]
    public async Task Edits_persist_across_a_fresh_service_on_the_same_db_no_reimport()
    {
        var svc1 = await NewServiceAsync(Config());
        svc1.SetProviderForKoboldAgentType("csharp", "testprov", "m1");
        svc1.SetProviderForAgent("wyvern", "testprov", "m1");

        // A second service over the same DB: the table is non-empty → no re-import; edits are visible.
        var svc2 = await NewServiceAsync(Config());
        var settings = svc2.GetUserSettings();
        settings.WyvernProvider.Should().Be("testprov");
        settings.WyvernModel.Should().Be("m1");
        settings.KoboldAgentTypeSettings.Should().ContainSingle(s => s.AgentType == "csharp" && s.Provider == "testprov");
    }

    [Fact]
    public async Task Removing_a_kobold_agent_type_override_is_reconciled_in_the_db()
    {
        var svc1 = await NewServiceAsync(Config());
        svc1.SetProviderForKoboldAgentType("csharp", "testprov", "m1");
        // Clearing it (both null) must delete the row, not leave a stale one.
        svc1.SetProviderForKoboldAgentType("csharp", null, null);

        var svc2 = await NewServiceAsync(Config());
        svc2.GetUserSettings().KoboldAgentTypeSettings.Should().BeEmpty();
    }

    [Fact]
    public async Task Providers_are_loaded_from_the_db_into_the_public_api()
    {
        var svc = await NewServiceAsync(Config());
        svc.GetAllProviders().Select(p => p.Name).Should().BeEquivalentTo(new[] { "claude", "testprov" });
        svc.GetAvailableProviders().Should().OnlyContain(p => p.IsEnabled);
    }

    [Fact]
    public async Task The_configured_default_is_imported_with_the_providers()
    {
        // TASK-382: it was dropped, and every agent with no assignment had no provider after the first master key
        var svc = await NewServiceAsync(Config());

        svc.GetDefaultProvider().Should().Be("claude");
        svc.GetProviderSettingsForAgent("dragon").provider.Should().Be("claude");
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("testprov")]
    public async Task A_configured_default_that_is_unknown_or_disabled_is_not_imported(string name)
    {
        var config = Config();
        config.DefaultProvider = name;
        config.Providers[1].IsEnabled = false;

        (await NewServiceAsync(config)).GetDefaultProvider().Should().BeEmpty();
    }

    [Fact]
    public async Task Two_names_differing_only_in_case_do_not_stop_the_start()
    {
        await NewServiceAsync(Config());
        var repo = new SqlProviderConfigRepository(_dbPath);
        await repo.InitializeAsync();
        await repo.UpsertProviderAsync(new() { Name = "Claude", Type = "openai", Enabled = true });

        var svc = await NewServiceAsync(Config());

        svc.GetAllProviders().Select(p => p.Name).Should().BeEquivalentTo(["claude", "testprov"], "the first one stays");
        await svc.DeleteProviderAsync("Claude");
        (await repo.GetAllProvidersAsync()).Select(p => p.Name).Should().BeEquivalentTo(["claude", "testprov"]);
        svc.GetDefaultProvider().Should().Be("claude", "deleting the second one leaves the first as it was");
    }

    [Fact]
    public async Task A_key_no_master_reads_is_reported_not_thrown()
    {
        await NewServiceAsync(Config(), ProviderKeyProtection.FromMasters("k1", new Dictionary<string, string> { ["k1"] = "lost passphrase" }));
        var svc = await NewServiceAsync(Config(),
            ProviderKeyProtection.FromMasters("k2", new Dictionary<string, string> { ["k2"] = FieldCipher.GenerateMasterSecret() }));

        var (valid, message) = svc.ValidateProvider("claude");

        valid.Should().BeFalse();
        message.Should().Contain("Set the key again");
        var use = () => svc.GetProviderSettingsForAgent("dragon");
        use.Should().Throw<InvalidOperationException>().WithMessage("*'claude'*Set the key again*");
    }

    [Theory]
    [InlineData("from-zai", "from-zhipu", "from-zai")]
    [InlineData(null, "from-zhipu", "from-zhipu")]
    public void The_Z_AI_key_is_read_from_either_variable(string? zai, string? zhipu, string expected)
    {
        var (zaiBefore, zhipuBefore) = (Environment.GetEnvironmentVariable("ZAI_API_KEY"), Environment.GetEnvironmentVariable("ZHIPU_API_KEY"));
        Environment.SetEnvironmentVariable("ZAI_API_KEY", zai);
        Environment.SetEnvironmentVariable("ZHIPU_API_KEY", zhipu);
        try
        {
            var svc = new ProviderConfigurationService(NullLogger<ProviderConfigurationService>.Instance, Options.Create(new KoboldLairConfiguration
            {
                DefaultProvider = "glm",
                Providers = [new ProviderConfig { Name = "glm", Type = "zai", DefaultModel = "m", IsEnabled = true, RequiresApiKey = true, CompatibleAgents = ["all"] }]
            }), _userSettingsPath);

            svc.ValidateProvider("glm").isValid.Should().BeTrue();
            svc.GetProviderSettingsForAgent("dragon").config["apiKey"].Should().Be(expected);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZAI_API_KEY", zaiBefore);
            Environment.SetEnvironmentVariable("ZHIPU_API_KEY", zhipuBefore);
        }
    }

    [Fact]
    public async Task Default_provider_is_a_db_flag_with_no_appsettings_fallback()
    {
        var config = Config();
        config.DefaultProvider = "";
        var svc = await NewServiceAsync(config);
        svc.GetDefaultProvider().Should().BeEmpty();

        svc.SetDefaultProvider("testprov");
        svc.GetDefaultProvider().Should().Be("testprov");

        // Persists across a fresh service on the same DB.
        var svc2 = await NewServiceAsync(Config());
        svc2.GetDefaultProvider().Should().Be("testprov");

        // Unknown provider rejected.
        var act = () => svc2.SetDefaultProvider("does-not-exist");
        act.Should().Throw<ArgumentException>();
    }
}
