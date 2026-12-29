namespace Freestore.Data.Encryption;

/// <summary>Builds the protector from configuration values; kept free of any configuration API so the rule is testable.</summary>
public static class SecretProtectorFactory
{
    private const string KeyAdvice = "It must be 32 random bytes encoded as base64 (generate one with: openssl rand -base64 32).";

    /// <summary>
    /// A blank master key means "not configured" and gives <see cref="NoSecretProtector"/>. A key that
    /// is set but unusable throws: falling back to plain text on a typo would be the worst outcome, so
    /// the application should refuse to start. Messages never repeat the key.
    /// </summary>
    public static ISecretProtector Create(string? masterKey, IEnumerable<string?>? previousKeys = null)
    {
        var previous = (previousKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();

        if (string.IsNullOrWhiteSpace(masterKey))
        {
            if (previous.Count > 0)
                throw new SecretProtectionException("Secrets:PreviousKeys is set but Secrets:MasterKey is not.");
            return new NoSecretProtector();
        }

        return new AesGcmSecretProtector(
            Decode(masterKey, "Secrets:MasterKey"),
            previous.Select((k, i) => Decode(k!, $"Secrets:PreviousKeys[{i}]")).ToList());
    }

    private static byte[] Decode(string value, string name)
    {
        try
        {
            var bytes = Convert.FromBase64String(value.Trim());
            if (bytes.Length == 32) return bytes;
        }
        catch (FormatException)
        {
            // fall through to the same message: the shape is wrong either way
        }

        throw new SecretProtectionException($"{name} is not a valid key. {KeyAdvice}");
    }
}
