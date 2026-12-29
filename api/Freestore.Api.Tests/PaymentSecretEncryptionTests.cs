using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Freestore.Data;
using Freestore.Data.Common;
using Freestore.Data.Encryption;
using Freestore.Data.Entities;
using Freestore.Data.ValueObjects.Tenant;
using Freestore.Payment;
using Freestore.Payment.Providers.NetsEasy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F06 / D07: a payment provider's gateway keys used to sit in the database as plain JSON, so a copy of
/// the file, a backup or a volume snapshot was enough to use them. They are now encrypted with a master
/// key that lives in configuration, outside the data.
/// </summary>
public class SecretProtectorTests
{
    private const string Purpose = "Freestore.Market.PaymentProviders/nets-easy";

    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);
    private static string Base64(byte[] key) => Convert.ToBase64String(key);

    [Fact]
    public void A_value_round_trips_and_the_stored_form_does_not_contain_it()
    {
        var protector = new AesGcmSecretProtector(NewKey());

        var stored = protector.Protect("sk_live_abc123", Purpose);

        Assert.StartsWith("enc:v1:", stored);
        Assert.DoesNotContain("sk_live_abc123", stored);
        Assert.Equal("sk_live_abc123", protector.Unprotect(stored, Purpose));
    }

    [Fact]
    public void The_same_value_is_stored_differently_each_time()
    {
        var protector = new AesGcmSecretProtector(NewKey());

        Assert.NotEqual(protector.Protect("same", Purpose), protector.Protect("same", Purpose)); // fresh nonce
    }

    [Fact]
    public void An_edited_value_is_refused_instead_of_decrypting_to_something_else()
    {
        var protector = new AesGcmSecretProtector(NewKey());
        var stored = protector.Protect("sk_live_abc123", Purpose);
        var edited = stored[..^6] + (stored[^6] == 'A' ? 'B' : 'A') + stored[^5..];

        Assert.Throws<SecretProtectionException>(() => protector.Unprotect(edited, Purpose));
    }

    [Fact]
    public void A_value_moved_to_another_setting_is_refused()
    {
        var protector = new AesGcmSecretProtector(NewKey());
        var stored = protector.Protect("sk_live_abc123", Purpose);

        Assert.Throws<SecretProtectionException>(() => protector.Unprotect(stored, "Freestore.Market.PaymentProviders/other"));
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("enc:v1:")]
    [InlineData("enc:v1:abcd1234:not base64!")]
    [InlineData("enc:v1:abcd1234:AAAA")] // far too short to hold a nonce and a tag
    public void Anything_that_is_not_a_valid_stored_value_is_refused(string value)
        => Assert.Throws<SecretProtectionException>(() => new AesGcmSecretProtector(NewKey()).Unprotect(value, Purpose));

    [Fact]
    public void A_value_from_another_key_is_refused_and_the_message_does_not_leak_it()
    {
        var stored = new AesGcmSecretProtector(NewKey()).Protect("sk_live_abc123", Purpose);

        var ex = Assert.Throws<SecretProtectionException>(() => new AesGcmSecretProtector(NewKey()).Unprotect(stored, Purpose));

        Assert.DoesNotContain("sk_live_abc123", ex.Message);
        Assert.Contains("Secrets:PreviousKeys", ex.Message);
    }

    [Fact]
    public void A_previous_key_still_reads_old_values_and_flags_them_for_rewriting()
    {
        var oldKey = NewKey();
        var storedUnderOld = new AesGcmSecretProtector(oldKey).Protect("sk_live_abc123", Purpose);
        var rotated = new AesGcmSecretProtector(NewKey(), [oldKey]);

        Assert.Equal("sk_live_abc123", rotated.Unprotect(storedUnderOld, Purpose));
        Assert.False(rotated.UsesCurrentKey(storedUnderOld));
        Assert.True(rotated.UsesCurrentKey(rotated.Protect("x", Purpose)));
    }

    [Fact]
    public void A_blank_key_means_not_configured()
    {
        Assert.False(SecretProtectorFactory.Create(null).IsEnabled);
        Assert.False(SecretProtectorFactory.Create("  ").IsEnabled);
        Assert.True(SecretProtectorFactory.Create(Base64(NewKey())).IsEnabled);
    }

    [Theory]
    [InlineData("not base64 at all!")]
    [InlineData("c2hvcnQ=")]   // valid base64, five bytes
    public void A_key_that_is_set_but_unusable_is_an_error_that_does_not_repeat_it(string key)
    {
        var ex = Assert.Throws<SecretProtectionException>(() => SecretProtectorFactory.Create(key));

        Assert.DoesNotContain(key, ex.Message);
        Assert.Contains("Secrets:MasterKey", ex.Message);
    }

    [Fact]
    public void Previous_keys_without_a_current_key_are_an_error()
        => Assert.Throws<SecretProtectionException>(() => SecretProtectorFactory.Create("", [Base64(NewKey())]));

    [Fact]
    public void Without_a_key_values_stay_as_they_are_but_encrypted_ones_are_not_passed_off_as_readable()
    {
        var none = new NoSecretProtector();
        var encrypted = new AesGcmSecretProtector(NewKey()).Protect("sk_live_abc123", Purpose);

        Assert.Equal("{\"a\":1}", none.Protect("{\"a\":1}", Purpose));
        Assert.Throws<SecretProtectionException>(() => none.Unprotect(encrypted, Purpose));
    }
}

/// <summary>What ends up in the database column, and what the rest of the code gets back from it.</summary>
[Collection("DataStore")]
public class PaymentSecretStorageTests : IDisposable
{
    private const string Canary = "sk_live_canary_8d41f0";
    private const string MarketId = "f06-market";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly DbContextOptions<FreestoreDbContext> _options;

    public PaymentSecretStorageTests()
    {
        SecretProtection.Configure(new NoSecretProtector());

        _connection.Open();
        _options = new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite(_connection).Options;
        using (var context = new FreestoreDbContext(_options)) context.Database.EnsureCreated();
        DataStore.Instance.InitializeDatabase(_options);
    }

    public void Dispose()
    {
        SecretProtection.Configure(new NoSecretProtector()); // process-wide: leave it as the other tests expect it
        _connection.Dispose();
    }

    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);
    private static void UseKey(byte[] key, params byte[][] previous) => SecretProtection.Configure(new AesGcmSecretProtector(key, previous));
    private static void UseNoKey() => SecretProtection.Configure(new NoSecretProtector());

    private static Market NewMarket() => new()
    {
        Id = MarketId,
        TenantId = "tenant-a",
        Name = "F06 market",
        Code = "F06",
        Currency = "USD",
        Status = "active",
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
        Settings = new MarketSettings
        {
            OrderStatusAfterPayment = "processing",
            PaymentProviders = new Dictionary<string, JsonElement>
            {
                ["nets-easy"] = JsonSerializer.SerializeToElement(new { liveSecretKey = Canary, testMode = false })
            }
        }
    };

    private string Raw()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT Settings FROM Markets WHERE Id = $id";
        command.Parameters.AddWithValue("$id", MarketId);
        return (string)command.ExecuteScalar()!;
    }

    private void WriteRaw(string json)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE Markets SET Settings = $json WHERE Id = $id";
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$id", MarketId);
        command.ExecuteNonQuery();
    }

    /// <summary>The stored form of the nets-easy entry: an object (plain text) or an "enc:v1:" string.</summary>
    private JsonElement StoredEntry(string alias = "nets-easy")
        => JsonDocument.Parse(Raw()).RootElement.GetProperty("PaymentProviders").GetProperty(alias).Clone();

    private static JsonElement ReadEntry()
        => DataStore.Instance.GetMarket(MarketId)!.Settings!.PaymentProviders!["nets-easy"];

    private static string? ReadSecret()
        => ReadEntry() is { ValueKind: JsonValueKind.Object } entry ? entry.GetProperty("liveSecretKey").GetString() : null;

    // ── What is written ─────────────────────────────────────────────────────

    [Fact]
    public void With_a_key_the_provider_settings_are_encrypted_in_the_database_and_read_back_unchanged()
    {
        UseKey(NewKey());

        DataStore.Instance.AddMarket(NewMarket());

        var raw = Raw();
        Assert.DoesNotContain(Canary, raw);
        Assert.StartsWith("enc:v1:", StoredEntry().GetString());
        Assert.Contains("\"OrderStatusAfterPayment\":\"processing\"", raw); // only the provider entries are encrypted
        Assert.Equal(Canary, ReadSecret());
    }

    [Fact]
    public void Without_a_key_nothing_changes_the_settings_stay_plain_as_before()
    {
        DataStore.Instance.AddMarket(NewMarket());

        Assert.Contains(Canary, Raw());
        Assert.Equal(JsonValueKind.Object, StoredEntry().ValueKind);
        Assert.Equal(Canary, ReadSecret());
    }

    [Fact]
    public void Saving_a_market_again_keeps_the_secret_encrypted()
    {
        UseKey(NewKey());
        DataStore.Instance.AddMarket(NewMarket());

        var market = DataStore.Instance.GetMarket(MarketId)!;
        market.Settings!.OrderStatusAfterPayment = "paid";
        DataStore.Instance.UpdateMarket(market);

        Assert.DoesNotContain(Canary, Raw());
        Assert.Equal(Canary, ReadSecret());
    }

    // ── Turning encryption on for data that is already there ────────────────

    [Fact]
    public void Rows_written_before_a_key_existed_are_readable_and_the_startup_pass_encrypts_them_once()
    {
        DataStore.Instance.AddMarket(NewMarket());     // plain
        UseKey(NewKey());

        Assert.Equal(Canary, ReadSecret());            // readable as soon as the key is set
        Assert.Contains(Canary, Raw());                // ... but still plain on disk

        var first = Migrate();
        var second = Migrate();

        Assert.Equal(1, first.Rewritten);
        Assert.DoesNotContain(Canary, Raw());
        Assert.Equal(Canary, ReadSecret());
        Assert.Equal(0, second.Rewritten);             // repeatable: nothing left to do
    }

    [Fact]
    public void The_startup_pass_does_nothing_without_a_key()
    {
        DataStore.Instance.AddMarket(NewMarket());

        var result = Migrate();

        Assert.Equal(0, result.Rewritten);
        Assert.Contains(Canary, Raw());
    }

    // ── Rotation ────────────────────────────────────────────────────────────

    [Fact]
    public void After_a_rotation_the_old_key_reads_until_the_startup_pass_moves_data_to_the_new_one()
    {
        var oldKey = NewKey();
        var newKey = NewKey();
        UseKey(oldKey);
        DataStore.Instance.AddMarket(NewMarket());

        UseKey(newKey, oldKey);
        Assert.Equal(Canary, ReadSecret());            // still readable through Secrets:PreviousKeys
        Assert.Equal(1, Migrate().Rewritten);

        UseKey(newKey);                                // the old key is no longer needed
        Assert.Equal(Canary, ReadSecret());
        Assert.Equal(0, Migrate().Rewritten);
    }

    // ── What goes wrong, and that it goes wrong safely ──────────────────────

    [Fact]
    public void When_the_key_is_gone_the_market_still_loads_the_provider_counts_as_not_configured_and_nothing_is_destroyed()
    {
        var key = NewKey();
        UseKey(key);
        DataStore.Instance.AddMarket(NewMarket());
        var stored = StoredEntry().GetString();

        UseNoKey();

        Assert.NotEqual(JsonValueKind.Object, ReadEntry().ValueKind);          // the payment code reads only objects
        Assert.Equal(string.Empty, PaymentSettings.Read<NetsEasySettings>(ReadEntry()).LiveSecretKey ?? string.Empty);

        var market = DataStore.Instance.GetMarket(MarketId)!;                  // saving something unrelated
        market.Settings!.OrderStatusAfterPayment = "paid";
        DataStore.Instance.UpdateMarket(market);

        Assert.Equal(stored, StoredEntry().GetString());                       // the ciphertext is written back as it was
        UseKey(key);
        Assert.Equal(Canary, ReadSecret());                                    // and the key brings it all back
    }

    [Fact]
    public void An_edited_value_is_treated_as_not_configured_not_as_garbage()
    {
        UseKey(NewKey());
        DataStore.Instance.AddMarket(NewMarket());
        var stored = StoredEntry().GetString()!;
        var edited = stored[..^6] + (stored[^6] == 'A' ? 'B' : 'A') + stored[^5..];

        // The column holds the JSON-escaped form ('+' is written as +), so replace that, not the raw string
        var before = Raw();
        WriteRaw(before.Replace(JsonSerializer.Serialize(stored), JsonSerializer.Serialize(edited)));
        Assert.NotEqual(before, Raw()); // the edit really happened

        Assert.NotEqual(JsonValueKind.Object, ReadEntry().ValueKind);
    }

    [Fact]
    public void A_value_moved_under_another_provider_alias_is_not_accepted_there()
    {
        UseKey(NewKey());
        DataStore.Instance.AddMarket(NewMarket());
        WriteRaw(Raw().Replace("\"nets-easy\"", "\"other-provider\""));

        var moved = DataStore.Instance.GetMarket(MarketId)!.Settings!.PaymentProviders!["other-provider"];

        Assert.NotEqual(JsonValueKind.Object, moved.ValueKind);
    }

    [Fact]
    public void The_startup_pass_reports_what_it_cannot_read_and_leaves_it_alone()
    {
        UseKey(NewKey());
        DataStore.Instance.AddMarket(NewMarket());
        var before = Raw();

        UseKey(NewKey());                              // a different key and no previous one

        var result = Migrate();

        Assert.Equal(0, result.Rewritten);
        Assert.Equal(1, result.Unreadable);
        Assert.Equal(before, Raw());
    }

    private PaymentSecretsMigration.Result Migrate()
    {
        using var context = new FreestoreDbContext(_options);
        return PaymentSecretsMigration.Run(context);
    }
}

/// <summary>The API started with a master key: the file is encrypted, and what the endpoints return is not.</summary>
public sealed class EncryptingApiFactory : ApiFactory
{
    protected override string? MasterKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}

public sealed class UnusableKeyApiFactory : ApiFactory
{
    protected override string? MasterKey => "this-is-not-a-key";
}

[Collection("DataStore")]
public class PaymentSecretHttpTests : IClassFixture<EncryptingApiFactory>
{
    private readonly EncryptingApiFactory _api;

    public PaymentSecretHttpTests(EncryptingApiFactory api) => _api = api;

    private string RawSettings(string marketId)
    {
        using var connection = new SqliteConnection($"Data Source={_api.DbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Settings FROM Markets WHERE Id = $id";
        command.Parameters.AddWithValue("$id", marketId);
        return (string)command.ExecuteScalar()!;
    }

    private string Url(Market market, string suffix = "") => $"api/v1/admin/markets/{market.Id}{suffix}";

    [Fact]
    public async Task A_market_stored_by_the_running_API_is_encrypted_in_the_file()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        var raw = RawSettings(market.Id);

        Assert.DoesNotContain(ApiFactory.PaymentSecretOf(market.Id), raw);
        Assert.Contains("enc:v1:", raw);

        // and the application still reads it: the payment settings endpoint works
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(Url(market, "/payment-providers"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task What_the_endpoints_return_is_unchanged_masked_in_the_list_the_real_value_on_request()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var secret = ApiFactory.PaymentSecretOf(market.Id);
        var client = _api.ClientWithKey(ApiFactory.KeyTenantA);

        var list = await (await client.GetAsync(Url(market, "/payment-providers"))).Content.ReadAsStringAsync();
        var one = await (await client.GetAsync(Url(market, "/payment-providers/nets-easy/secrets/liveSecretKey"))).Content.ReadAsStringAsync();
        // The Market entity endpoints take a login, not an API key (AdminOnly)
        var entity = await (await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA)
            .GetAsync(Url(market))).Content.ReadAsStringAsync();

        Assert.DoesNotContain(secret, list);            // masking is kept
        Assert.Contains("********", list);
        Assert.Contains(secret, one);                   // secrets/{key} still returns it
        Assert.Contains(secret, entity);                // F47, accepted and not part of this change
        Assert.DoesNotContain("enc:v1:", entity);       // never the ciphertext
    }

    [Fact]
    public async Task A_provider_saved_through_the_endpoint_is_encrypted_and_can_be_read_back()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var client = _api.ClientWithKey(ApiFactory.KeyTenantA);
        const string newSecret = "sk_live_saved_through_put_77aa";

        var put = await client.PutAsync(Url(market, "/payment-providers/nets-easy"),
            new StringContent($$"""{"liveSecretKey":"{{newSecret}}","testMode":false}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain(newSecret, RawSettings(market.Id));
        var back = await (await client.GetAsync(Url(market, "/payment-providers/nets-easy/secrets/liveSecretKey"))).Content.ReadAsStringAsync();
        Assert.Contains(newSecret, back);
    }

    [Fact]
    public void A_master_key_that_is_set_but_unusable_stops_the_API_from_starting()
    {
        using var broken = new UnusableKeyApiFactory();

        var ex = Assert.ThrowsAny<Exception>(() => broken.CreateClient());

        Assert.Contains("Secrets:MasterKey", ex.ToString());
        Assert.DoesNotContain("this-is-not-a-key", ex.Message);
    }
}
