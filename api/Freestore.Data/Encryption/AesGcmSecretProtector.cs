using System.Security.Cryptography;
using System.Text;

namespace Freestore.Data.Encryption;

/// <summary>
/// AES-256-GCM with a random nonce per value.
/// <list type="bullet">
/// <item>The AES key is derived from the master key with HKDF-SHA256, so the master key itself is never
/// used directly and could serve another purpose later without the two sharing key material.</item>
/// <item>GCM authenticates as well as encrypts: an edited value fails to decrypt instead of yielding
/// garbage. The <c>purpose</c> is authenticated too (as associated data), so a value moved to another
/// setting fails the same way.</item>
/// <item>Stored form: <c>enc:v1:&lt;keyId&gt;:&lt;base64 of nonce, ciphertext and tag&gt;</c>. The key id
/// (a short fingerprint, not secret) says which key encrypted it, which is what makes rotation work:
/// the old key goes into <c>Secrets:PreviousKeys</c>, and startup re-encrypts under the new one.</item>
/// </list>
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    public const string Prefix = "enc:v1:";

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] KeyInfo = Encoding.UTF8.GetBytes("Freestore.PaymentSecrets/AES-256-GCM/v1");

    private readonly string _currentId;
    private readonly byte[] _currentKey;
    private readonly Dictionary<string, byte[]> _keysById = new(StringComparer.Ordinal);

    /// <param name="masterKey">32 random bytes.</param>
    /// <param name="previousMasterKeys">Keys values may still be encrypted under; read-only, never used to encrypt.</param>
    public AesGcmSecretProtector(byte[] masterKey, IEnumerable<byte[]>? previousMasterKeys = null)
    {
        (_currentId, _currentKey) = Derive(masterKey);
        _keysById[_currentId] = _currentKey;

        foreach (var previous in previousMasterKeys ?? [])
        {
            var (id, key) = Derive(previous);
            _keysById.TryAdd(id, key);
        }
    }

    public bool IsEnabled => true;

    /// <summary>True when <paramref name="value"/> is in the stored form (whether or not it can be read).</summary>
    public static bool IsProtected(string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string plaintext, string purpose)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        var plain = Encoding.UTF8.GetBytes(plaintext);
        var payload = new byte[NonceSize + plain.Length + TagSize];
        RandomNumberGenerator.Fill(payload.AsSpan(0, NonceSize));

        using var aes = new AesGcm(_currentKey, TagSize);
        aes.Encrypt(
            payload.AsSpan(0, NonceSize),
            plain,
            payload.AsSpan(NonceSize, plain.Length),
            payload.AsSpan(NonceSize + plain.Length, TagSize),
            Encoding.UTF8.GetBytes(purpose));

        return $"{Prefix}{_currentId}:{Convert.ToBase64String(payload)}";
    }

    public string Unprotect(string protectedValue, string purpose)
    {
        if (!TryParse(protectedValue, out var keyId, out var payload))
            throw new SecretProtectionException("The value is not in the expected encrypted format.");

        if (!_keysById.TryGetValue(keyId, out var key))
            throw new SecretProtectionException(
                $"The value was encrypted with key {keyId}, which is not configured. " +
                "Add that key to Secrets:PreviousKeys to read it.");

        var plain = new byte[payload.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                payload.AsSpan(0, NonceSize),
                payload.AsSpan(NonceSize, plain.Length),
                payload.AsSpan(NonceSize + plain.Length, TagSize),
                plain,
                Encoding.UTF8.GetBytes(purpose));
        }
        catch (CryptographicException ex)
        {
            throw new SecretProtectionException(
                $"The value encrypted with key {keyId} failed authentication: it was edited, " +
                "or it belongs to a different setting.", ex);
        }

        return Encoding.UTF8.GetString(plain);
    }

    public bool UsesCurrentKey(string protectedValue)
        => TryParse(protectedValue, out var keyId, out _) && keyId == _currentId;

    private static bool TryParse(string value, out string keyId, out byte[] payload)
    {
        keyId = string.Empty;
        payload = [];

        if (!IsProtected(value)) return false;

        var rest = value.AsSpan(Prefix.Length);
        var separator = rest.IndexOf(':');
        if (separator <= 0) return false;

        keyId = rest[..separator].ToString();
        try
        {
            payload = Convert.FromBase64String(rest[(separator + 1)..].ToString());
        }
        catch (FormatException)
        {
            return false;
        }

        return payload.Length >= NonceSize + TagSize;
    }

    private static (string Id, byte[] Key) Derive(byte[] masterKey)
    {
        if (masterKey.Length != KeySize)
            throw new SecretProtectionException($"A master key must be {KeySize} bytes.");

        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeySize, salt: null, info: KeyInfo);
        var id = Convert.ToHexString(SHA256.HashData(key))[..8].ToLowerInvariant();
        return (id, key);
    }
}
