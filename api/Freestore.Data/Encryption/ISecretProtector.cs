namespace Freestore.Data.Encryption;

/// <summary>
/// Encrypts the values the platform has to keep AND read back later, such as a payment gateway's
/// secret key. (Values that are only ever compared, like API keys, are hashed instead.)
/// <para>
/// The point is that a copy of the database, a backup or a volume snapshot is not enough to use the
/// credentials in it: the key lives outside the data, in configuration (<c>Secrets:MasterKey</c>),
/// wherever the deployment keeps its secrets. Where it comes from is the host's business: an
/// environment variable, a Kubernetes secret, an Azure App Service setting that points into Key Vault.
/// </para>
/// </summary>
public interface ISecretProtector
{
    /// <summary>False when no master key is configured: <see cref="Protect"/> then returns its input.</summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> and binds the result to <paramref name="purpose"/>, so a
    /// value copied into a different setting does not decrypt there.
    /// </summary>
    string Protect(string plaintext, string purpose);

    /// <summary>
    /// The inverse of <see cref="Protect"/>. Throws <see cref="SecretProtectionException"/> when the
    /// value cannot be read: the key is missing, the value was edited, or it belongs to another purpose.
    /// </summary>
    string Unprotect(string protectedValue, string purpose);

    /// <summary>True when <paramref name="protectedValue"/> was encrypted with the key in use now.</summary>
    bool UsesCurrentKey(string protectedValue);
}

/// <summary>A protected value that cannot be read, or a key that cannot be used. Never carries a secret.</summary>
public class SecretProtectionException : Exception
{
    public SecretProtectionException(string message) : base(message) { }
    public SecretProtectionException(string message, Exception inner) : base(message, inner) { }
}
