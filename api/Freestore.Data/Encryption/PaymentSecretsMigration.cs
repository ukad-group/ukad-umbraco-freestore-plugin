using System.Data;
using System.Text.Json;
using Freestore.Data.ValueObjects.Tenant;
using Microsoft.EntityFrameworkCore;

namespace Freestore.Data.Encryption;

/// <summary>
/// Startup pass that brings stored payment provider settings in line with the configured key: plain
/// rows (everything written before encryption existed) become encrypted, and rows encrypted under a key
/// that is now only in <c>Secrets:PreviousKeys</c> are re-encrypted under the current one.
/// <para>
/// Repeatable: a row already under the current key is left alone, so the second run does nothing. It
/// only does anything when a key is configured; without one the data stays as it is.
/// </para>
/// </summary>
public static class PaymentSecretsMigration
{
    /// <param name="Rewritten">Markets saved again.</param>
    /// <param name="Unreadable">Provider entries that could not be decrypted (left untouched).</param>
    public sealed record Result(int Rewritten, int Unreadable);

    public static Result Run(FreestoreDbContext context)
    {
        var protector = SecretProtection.Current;
        if (!protector.IsEnabled) return new Result(0, 0);

        var marketsToRewrite = new List<string>();
        var unreadable = 0;

        // The raw column, not the entity: the entity is already decrypted, and what is needed here is
        // how each entry is stored.
        foreach (var (id, json) in ReadRawSettings(context))
        {
            var (needsRewrite, unreadableEntries) = Inspect(json, protector);
            unreadable += unreadableEntries;
            if (needsRewrite) marketsToRewrite.Add(id);
        }

        if (marketsToRewrite.Count == 0) return new Result(0, unreadable);

        foreach (var market in context.Markets.Where(m => marketsToRewrite.Contains(m.Id)).ToList())
        {
            // Nothing changed on the entity itself; mark the column so it is written (and so encrypted) again.
            context.Entry(market).Property(m => m.Settings).IsModified = true;
        }

        context.SaveChanges();
        return new Result(marketsToRewrite.Count, unreadable);
    }

    private static (bool NeedsRewrite, int Unreadable) Inspect(string settingsJson, ISecretProtector protector)
    {
        using var document = JsonDocument.Parse(settingsJson);
        if (!document.RootElement.TryGetProperty(nameof(MarketSettings.PaymentProviders), out var bag)
            || bag.ValueKind != JsonValueKind.Object)
        {
            return (false, 0);
        }

        var needsRewrite = false;
        var unreadable = 0;

        foreach (var entry in bag.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.String || !AesGcmSecretProtector.IsProtected(entry.Value.GetString()))
            {
                needsRewrite = true; // plain text
                continue;
            }

            var stored = entry.Value.GetString()!;
            if (protector.UsesCurrentKey(stored)) continue;

            try
            {
                protector.Unprotect(stored, PaymentProviderBagConverter.PurposeFor(entry.Name));
                needsRewrite = true; // readable, but under an older key
            }
            catch (SecretProtectionException)
            {
                unreadable++; // cannot be re-encrypted without the key; the converter keeps it as it is
            }
        }

        return (needsRewrite, unreadable);
    }

    private static List<(string Id, string Settings)> ReadRawSettings(FreestoreDbContext context)
    {
        var connection = context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere) connection.Open();

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id, Settings FROM Markets WHERE Settings IS NOT NULL";

            var rows = new List<(string, string)>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
            return rows;
        }
        finally
        {
            if (openedHere) connection.Close();
        }
    }
}
