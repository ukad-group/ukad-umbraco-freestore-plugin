using System.Text.Json;
using System.Text.Json.Serialization;

namespace Freestore.Data.Encryption;

/// <summary>
/// Reads and writes <c>MarketSettings.PaymentProviders</c> (alias → the provider's own JSON settings) so
/// that each alias is stored as one encrypted string once a master key is configured.
/// <para>
/// The whole entry is encrypted, not just the fields a descriptor calls secret: this layer cannot see
/// the descriptors (they live in the payment project, which depends on this one), and nothing queries
/// inside the entry. It only touches the column, so what the API returns is unchanged.
/// </para>
/// <list type="bullet">
/// <item>Writing with no key configured stores the plain JSON object, as before.</item>
/// <item>Reading accepts both forms: a plain object (rows written before encryption) and an encrypted
/// string. That is what lets a deployment turn encryption on without a downtime or a manual step.</item>
/// <item>An entry that cannot be decrypted (key removed, value edited) is kept as the stored string,
/// logged once, and surfaces as "not configured" to the payment code, which only reads objects. It is
/// written back unchanged, so a missing key never destroys the data.</item>
/// </list>
/// </summary>
internal sealed class PaymentProviderBagConverter : JsonConverter<Dictionary<string, JsonElement>>
{
    /// <summary>What an entry is bound to, so one provider's value does not decrypt as another's.</summary>
    internal static string PurposeFor(string alias) => $"Freestore.Market.PaymentProviders/{alias}";

    public override Dictionary<string, JsonElement>? Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("PaymentProviders must be a JSON object.");

        var bag = new Dictionary<string, JsonElement>();
        foreach (var entry in document.RootElement.EnumerateObject())
            bag[entry.Name] = ReadEntry(entry.Name, entry.Value);

        return bag;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, JsonElement> bag, JsonSerializerOptions options)
    {
        var protector = SecretProtection.Current;

        writer.WriteStartObject();
        foreach (var (alias, value) in bag)
        {
            writer.WritePropertyName(alias);

            // Nothing to do without a key, and an entry kept in its encrypted form must not be encrypted twice.
            if (!protector.IsEnabled || IsStoredEncrypted(value))
                value.WriteTo(writer);
            else
                writer.WriteStringValue(protector.Protect(value.GetRawText(), PurposeFor(alias)));
        }
        writer.WriteEndObject();
    }

    private static JsonElement ReadEntry(string alias, JsonElement stored)
    {
        if (!IsStoredEncrypted(stored)) return stored.Clone();

        try
        {
            var json = SecretProtection.Current.Unprotect(stored.GetString()!, PurposeFor(alias));
            using var inner = JsonDocument.Parse(json);
            return inner.RootElement.Clone();
        }
        catch (Exception ex) when (ex is SecretProtectionException or JsonException)
        {
            SecretProtection.ReportUnreadable(alias, ex.Message);
            return stored.Clone();
        }
    }

    private static bool IsStoredEncrypted(JsonElement value)
        => value.ValueKind == JsonValueKind.String && AesGcmSecretProtector.IsProtected(value.GetString());
}
