using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Freestore.Data.Encryption;

/// <summary>
/// The protector the persistence layer uses, set once at startup (<c>Program.cs</c>) before the first
/// database access. It is ambient, not injected, because EF Core builds the model once and reuses it
/// for every context: a value converter cannot capture a per-context service, so it asks here, at the
/// moment it converts. Until <see cref="Configure"/> is called nothing is encrypted.
/// </summary>
public static class SecretProtection
{
    private static ISecretProtector _current = new NoSecretProtector();
    private static ILogger? _logger;
    private static readonly ConcurrentDictionary<string, byte> Reported = new();

    public static ISecretProtector Current => Volatile.Read(ref _current);

    public static void Configure(ISecretProtector protector, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(protector);
        Volatile.Write(ref _logger, logger);
        Volatile.Write(ref _current, protector);
        Reported.Clear();
    }

    /// <summary>
    /// Serializer options for the database column that holds <c>MarketSettings</c>: the defaults EF used
    /// before, plus the converter that encrypts the payment provider settings. The HTTP layer has its own
    /// options, so what API responses contain is untouched.
    /// </summary>
    public static JsonSerializerOptions StorageJson { get; } = new()
    {
        Converters = { new PaymentProviderBagConverter() }
    };

    /// <summary>
    /// A stored provider entry that could not be decrypted. Said once per cause, not on every read: a
    /// market list is read often, and the same line a thousand times hides the one that matters.
    /// </summary>
    internal static void ReportUnreadable(string alias, string reason)
    {
        if (!Reported.TryAdd($"{alias}|{reason}", 0)) return;

        Volatile.Read(ref _logger)?.LogError(
            "Payment provider settings for '{Alias}' cannot be decrypted and are treated as not configured: {Reason}",
            alias, reason);
    }
}
