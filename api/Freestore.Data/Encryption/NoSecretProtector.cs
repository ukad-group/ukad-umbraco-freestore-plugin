namespace Freestore.Data.Encryption;

/// <summary>
/// Used when no <c>Secrets:MasterKey</c> is configured: values are stored as they always were, in plain
/// text. It still refuses to pass an already-encrypted value off as readable, so removing the key from a
/// deployment that has encrypted data fails loudly instead of handing out ciphertext as a "secret".
/// </summary>
public sealed class NoSecretProtector : ISecretProtector
{
    public bool IsEnabled => false;

    public string Protect(string plaintext, string purpose) => plaintext;

    public string Unprotect(string protectedValue, string purpose)
        => AesGcmSecretProtector.IsProtected(protectedValue)
            ? throw new SecretProtectionException(
                "The value is encrypted but no Secrets:MasterKey is configured. Set the key it was encrypted with.")
            : protectedValue;

    public bool UsesCurrentKey(string protectedValue) => false;
}
