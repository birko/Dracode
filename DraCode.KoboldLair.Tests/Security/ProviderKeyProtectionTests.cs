using System.Security.Cryptography;
using System.Text;
using Birko.Security;
using Birko.Security.Encryption;
using DraCode.KoboldLair.Security;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Security;

/// <summary>
/// Provider API keys at rest on Birko's <see cref="FieldCipher"/> (TASK-130): a versioned envelope naming its master
/// key's id, bound to the provider's name; a passphrase master still works (hashed as before) and is reported; a value
/// in the old format (TASK-073's AES over SHA-256 of the master) still reads and is marked for migration; rotating to a
/// new key id keeps the old one readable until migrated.
/// </summary>
public class ProviderKeyProtectionTests
{
    private static readonly string Base64Master = FieldCipher.GenerateMasterSecret();

    private static async Task<ProviderKeyProtection> ProtectionAsync(string currentId, IDictionary<string, string> masters)
    {
        var protection = ProviderKeyProtection.FromMasters(currentId, masters.ToDictionary());
        await protection.InitializeAsync();
        return protection;
    }

    private static Task<ProviderKeyProtection> ProtectionAsync(string master) =>
        ProtectionAsync("k1", new Dictionary<string, string> { ["k1"] = master });

    /// <summary>A value as TASK-073's ProviderKeyCipher wrote it.</summary>
    private static string LegacyEncrypt(string plaintext, string master) =>
        new AesEncryptionProvider().EncryptString(plaintext, SHA256.HashData(Encoding.UTF8.GetBytes(master)));

    [Fact]
    public async Task A_key_round_trips_in_an_envelope_naming_its_key_id()
    {
        var protection = await ProtectionAsync(Base64Master);

        var stored = protection.Encrypt("claude", "sk-ant-secret")!;

        stored.Should().StartWith("bfc1:k1:").And.NotContain("sk-ant-secret");
        protection.Decrypt("claude", stored).Should().Be("sk-ant-secret");
        protection.NeedsMigration(stored).Should().BeFalse();
    }

    [Fact]
    public async Task A_key_is_bound_to_its_provider_name()
    {
        var protection = await ProtectionAsync(Base64Master);
        var stored = protection.Encrypt("claude", "sk-ant-secret")!;

        var act = () => protection.Decrypt("openai", stored);

        act.Should().Throw<CryptographicException>("a key copied to another provider's row must not read");
        protection.Decrypt("Claude", stored).Should().Be("sk-ant-secret", "provider names are case-insensitive");
    }

    [Fact]
    public async Task The_superseded_master_is_read_only_to_migrate()
    {
        // TASK-367
        const string placeholder = "${SOME_VARIABLE}";
        var before = await ProtectionAsync(placeholder);
        var protection = ProviderKeyProtection.FromMasters("k1", new Dictionary<string, string> { ["k1"] = Base64Master }, placeholder);
        await protection.InitializeAsync();

        foreach (var stored in new[] { before.Encrypt("claude", "sk-old")!, LegacyEncrypt("sk-old", placeholder) })
        {
            FluentActions.Invoking(() => protection.Decrypt("claude", stored)).Should().Throw<CryptographicException>();
            protection.IsUnderSupersededMaster("claude", stored).Should().BeTrue();
            protection.Decrypt("claude", protection.Migrate("claude", stored)).Should().Be("sk-old");
        }
        protection.IsUnderSupersededMaster("claude", protection.Encrypt("claude", "sk-new")).Should().BeFalse();
    }

    [Fact]
    public async Task Null_or_empty_passes_through_as_null()
    {
        var protection = await ProtectionAsync(Base64Master);
        protection.Encrypt("p", null).Should().BeNull();
        protection.Encrypt("p", "").Should().BeNull();
        protection.Decrypt("p", null).Should().BeNull();
        protection.Decrypt("p", "").Should().BeNull();
        protection.NeedsMigration(null).Should().BeFalse();
    }

    [Fact]
    public async Task A_base64_master_of_32_bytes_is_used_as_it_is_and_a_passphrase_is_reported()
    {
        (await ProtectionAsync(Base64Master)).UsesPassphrase.Should().BeFalse();
        (await ProtectionAsync("a short passphrase")).UsesPassphrase.Should().BeTrue();
        // base64, but too short to be a master: a passphrase
        (await ProtectionAsync(Convert.ToBase64String(new byte[16]))).UsesPassphrase.Should().BeTrue();

        var passphrase = await ProtectionAsync("a short passphrase");
        passphrase.Decrypt("p", passphrase.Encrypt("p", "secret")).Should().Be("secret");
    }

    [Fact]
    public async Task A_passphrase_master_is_stretched_as_before_so_the_same_passphrase_reads_its_keys()
    {
        var a = await ProtectionAsync("the same passphrase");
        var b = await ProtectionAsync("the same passphrase");
        var other = await ProtectionAsync("another passphrase");
        var stored = a.Encrypt("p", "secret");

        b.Decrypt("p", stored).Should().Be("secret");
        ((Action)(() => other.Decrypt("p", stored))).Should().Throw<CryptographicException>();
    }

    [Theory]
    [InlineData("unit-test-master-key")]
    [InlineData("base64")]
    public async Task A_value_in_the_old_format_still_reads_and_needs_migration(string master)
    {
        if (master == "base64") master = Base64Master;
        var protection = await ProtectionAsync(master);
        var legacy = LegacyEncrypt("sk-old", master);

        protection.NeedsMigration(legacy).Should().BeTrue();
        protection.Decrypt("claude", legacy).Should().Be("sk-old");

        var migrated = protection.Migrate("claude", legacy)!;
        migrated.Should().StartWith("bfc1:k1:");
        protection.NeedsMigration(migrated).Should().BeFalse();
        protection.Decrypt("claude", migrated).Should().Be("sk-old");
    }

    [Fact]
    public async Task An_old_format_value_under_a_previous_master_still_reads()
    {
        var protection = await ProtectionAsync("k2", new Dictionary<string, string> { ["k1"] = "old passphrase", ["k2"] = Base64Master });

        protection.Decrypt("p", LegacyEncrypt("sk-old", "old passphrase")).Should().Be("sk-old");
    }

    [Fact]
    public async Task Rotating_to_a_new_key_id_reads_the_old_one_until_migrated()
    {
        var k1 = await ProtectionAsync(Base64Master);
        var underK1 = k1.Encrypt("claude", "sk-ant-secret")!;
        var newMaster = FieldCipher.GenerateMasterSecret();

        var rotated = await ProtectionAsync("k2", new Dictionary<string, string> { ["k1"] = Base64Master, ["k2"] = newMaster });

        rotated.Decrypt("claude", underK1).Should().Be("sk-ant-secret");
        rotated.NeedsMigration(underK1).Should().BeTrue();
        var underK2 = rotated.Migrate("claude", underK1)!;
        underK2.Should().StartWith("bfc1:k2:");
        rotated.NeedsMigration(underK2).Should().BeFalse();

        var withoutK1 = await ProtectionAsync("k2", new Dictionary<string, string> { ["k2"] = newMaster });
        withoutK1.Decrypt("claude", underK2).Should().Be("sk-ant-secret", "once migrated, the previous key can be dropped");
    }

    [Fact]
    public async Task A_missing_master_is_a_clear_error()
    {
        var protection = new ProviderKeyProtection(new InMemorySecretProvider(), "k1");
        var act = async () => await protection.InitializeAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*master key*k1*");
    }

    [Fact]
    public async Task A_missing_previous_master_is_a_clear_error()
    {
        var secrets = new InMemorySecretProvider(new[]
        {
            new KeyValuePair<string, string?>(ProviderKeyProtection.SecretNamePrefix + "k2", Base64Master),
        });
        var protection = new ProviderKeyProtection(secrets, "k2", new[] { "k1" });
        var act = async () => await protection.InitializeAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*master key*k1*");
    }

    [Fact]
    public void Operating_before_initialize_throws()
    {
        var protection = new ProviderKeyProtection(new InMemorySecretProvider(), "k1");
        var act = () => protection.Encrypt("p", "x");
        act.Should().Throw<InvalidOperationException>().WithMessage("*InitializeAsync*");
    }
}
