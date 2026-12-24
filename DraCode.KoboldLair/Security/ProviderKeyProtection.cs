using System.Security.Cryptography;
using System.Text;
using Birko.Security;
using Birko.Security.Encryption;

namespace DraCode.KoboldLair.Security
{
    /// <summary>
    /// Provider API keys at rest (TASK-130), on Birko's <see cref="FieldCipher"/>: each key is stored as a versioned
    /// envelope (<c>bfc1:&lt;key id&gt;:…</c>) bound to its provider's name, so a key copied to another provider's row does
    /// not read. The master keys come through Birko's <see cref="ISecretProvider"/>, each under
    /// <see cref="SecretNamePrefix"/> plus its key id: the current one encrypts, the previous ones only read, so a
    /// rotated master keeps the keys stored under the old one readable until <see cref="Migrate"/> re-encrypts them.
    /// A master is a base64 string of at least 32 random bytes; anything else is a passphrase, hashed with SHA-256 as
    /// TASK-073 did, and reported by <see cref="UsesPassphrase"/>. A value in TASK-073's format (AES-GCM under SHA-256
    /// of the master, no envelope) still reads under any of the masters, and <see cref="NeedsMigration"/> says so.
    /// </summary>
    public sealed class ProviderKeyProtection
    {
        /// <summary>The <see cref="ISecretProvider"/> name of a master key is this prefix plus its key id.</summary>
        public const string SecretNamePrefix = "provider-config-master-key-";

        /// <summary>The key id of the master when none is configured.</summary>
        public const string DefaultKeyId = "k1";

        private readonly ISecretProvider _secrets;
        private readonly string _currentKeyId;
        private readonly string[] _previousKeyIds;
        private readonly AesEncryptionProvider _aes = new();
        private readonly string? _supersededMaster;
        private FieldCipher? _supersededCipher;
        private FieldCipher? _cipher;
        private List<byte[]> _legacyKeys = new();

        public ProviderKeyProtection(ISecretProvider secrets, string currentKeyId = DefaultKeyId, IEnumerable<string>? previousKeyIds = null,
            string? supersededMaster = null)
        {
            _supersededMaster = supersededMaster;
            _secrets = secrets;
            _currentKeyId = currentKeyId;
            _previousKeyIds = (previousKeyIds ?? []).Where(id => id != currentKeyId).Distinct(StringComparer.Ordinal).ToArray();
        }

        /// <summary>Protection over the given masters by key id, <paramref name="currentKeyId"/> encrypting.</summary>
        /// <param name="supersededMaster">
        /// A text that was the master by mistake (TASK-367). Only <see cref="Migrate"/>
        /// reads with it, never <see cref="Decrypt"/>.
        /// </param>
        public static ProviderKeyProtection FromMasters(string currentKeyId, IReadOnlyDictionary<string, string> masters,
            string? supersededMaster = null) =>
            new(new InMemorySecretProvider(masters.Select(m => new KeyValuePair<string, string?>(SecretNamePrefix + m.Key, m.Value))),
                currentKeyId, masters.Keys, supersededMaster);

        /// <summary>True when a master is a passphrase rather than a base64 string of 32 random bytes or more.</summary>
        public bool UsesPassphrase { get; private set; }

        /// <summary>The key id new values are encrypted under.</summary>
        public string CurrentKeyId => _currentKeyId;

        /// <summary>Reads the masters through the secret provider. Idempotent; a missing master is an error naming its id.</summary>
        public async Task InitializeAsync(CancellationToken ct = default)
        {
            if (_cipher != null) return;
            var masters = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var legacy = new List<byte[]>();
            var passphrase = false;
            foreach (var keyId in _previousKeyIds.Prepend(_currentKeyId))
            {
                var value = await _secrets.GetSecretAsync(SecretNamePrefix + keyId, ct);
                if (string.IsNullOrEmpty(value))
                    throw new InvalidOperationException(
                        $"The provider-config master key for key id '{keyId}' is not configured (KoboldLair:ProviderConfig:MasterKey, or PreviousMasterKeys:{keyId} for an earlier one).");
                var bytes = MasterBytes(value);
                passphrase |= bytes == null;
                // TASK-073 stretched every master, base64 or not, with SHA-256 of its text
                var hashed = SHA256.HashData(Encoding.UTF8.GetBytes(value));
                masters[keyId] = bytes ?? hashed;
                legacy.Add(hashed);
            }
            _legacyKeys = legacy;
            UsesPassphrase = passphrase;
            if (_supersededMaster != null)
            {
                var bytes = MasterBytes(_supersededMaster) ?? SHA256.HashData(Encoding.UTF8.GetBytes(_supersededMaster));
                // Under every known id, as the id may have been changed together with the master
                _supersededCipher = new FieldCipher(_currentKeyId, masters.Keys.ToDictionary(id => id, _ => bytes, StringComparer.Ordinal));
            }
            _cipher = new FieldCipher(_currentKeyId, masters);
        }

        /// <summary>Encrypts <paramref name="plaintext"/> for <paramref name="providerName"/>'s row. Null or empty in, null out.</summary>
        public string? Encrypt(string providerName, string? plaintext) =>
            string.IsNullOrEmpty(plaintext) ? null : Cipher().Encrypt(plaintext, AssociatedData(providerName));

        /// <summary>
        /// Decrypts a stored value for <paramref name="providerName"/>: an envelope under any known key id, or a value in
        /// TASK-073's format under any of the masters. Null or empty in, null out.
        /// </summary>
        /// <exception cref="CryptographicException">The value does not read for this provider under any known master.</exception>
        public string? Decrypt(string providerName, string? stored)
        {
            if (string.IsNullOrEmpty(stored)) return null;
            var cipher = Cipher();
            if (FieldCipher.IsEnvelope(stored))
                return cipher.Decrypt(stored, AssociatedData(providerName));

            foreach (var key in _legacyKeys)
            {
                try
                {
                    return _aes.DecryptString(stored, key);
                }
                catch (CryptographicException)
                {
                }
            }
            throw new CryptographicException("The stored provider key does not read under any configured master key.");
        }

        /// <summary>True for a stored value in TASK-073's format or under a key id other than the current one.</summary>
        public bool NeedsMigration(string? stored) =>
            !string.IsNullOrEmpty(stored) && (!FieldCipher.IsEnvelope(stored) || Cipher().NeedsReencryption(stored));

        /// <summary>The stored value re-encrypted under the current key id.</summary>
        /// <exception cref="CryptographicException">The value does not read for this provider.</exception>
        public string? Migrate(string providerName, string? stored) => Encrypt(providerName,
            IsUnderSupersededMaster(providerName, stored, out var plaintext) ? plaintext : Decrypt(providerName, stored));

        /// <summary>
        /// True for a stored value that only the superseded master reads: it needs <see cref="Migrate"/>, though its key id is
        /// the current one, and what it protects should be replaced.
        /// </summary>
        public bool IsUnderSupersededMaster(string providerName, string? stored) => IsUnderSupersededMaster(providerName, stored, out _);

        private bool IsUnderSupersededMaster(string providerName, string? stored, out string? plaintext)
        {
            plaintext = null;
            if (_supersededCipher == null || string.IsNullOrEmpty(stored))
                return false;
            try { Decrypt(providerName, stored); return false; }
            catch (CryptographicException) { }
            try
            {
                plaintext = FieldCipher.IsEnvelope(stored)
                    ? _supersededCipher.Decrypt(stored, AssociatedData(providerName))
                    : _aes.DecryptString(stored, SHA256.HashData(Encoding.UTF8.GetBytes(_supersededMaster!)));
                return true;
            }
            catch (CryptographicException) { return false; }
        }

        private FieldCipher Cipher() => _cipher
            ?? throw new InvalidOperationException("ProviderKeyProtection.InitializeAsync must be called before Encrypt/Decrypt");

        // provider names are case-insensitive everywhere else, so the binding is too
        private static string AssociatedData(string providerName) => "provider-api-key:" + providerName.ToLowerInvariant();

        /// <summary>The master's bytes when it is base64 of at least 32 bytes; null for a passphrase.</summary>
        private static byte[]? MasterBytes(string value)
        {
            var buffer = new byte[value.Length];
            return Convert.TryFromBase64String(value, buffer, out var written) && written >= FieldCipher.MinimumMasterSecretBytes
                ? buffer[..written]
                : null;
        }
    }
}
