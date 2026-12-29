using System.Net;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F05: how an <c>X-API-Key</c> is checked. The handler used to load every active key into memory on every
/// request, accept the seed format <c>hash_of_&lt;key&gt;</c> (the raw key, so a "hash" in name only), compare
/// with a plain <c>Equals</c>, ignore <c>ExpiresAt</c>, and write <c>LastUsedAt</c> on every call.
/// <para>
/// The key goes through the real pipeline here (<see cref="ApiFactory"/>) because that is where a 401
/// comes from; <c>GET api/v1/orders</c> is just a route that needs a login or key.
/// </para>
/// </summary>
[Collection("DataStore")]
public class ApiKeyAuthenticationTests : IClassFixture<ApiFactory>
{
    private const string Orders = "api/v1/orders";

    private readonly ApiFactory _api;

    public ApiKeyAuthenticationTests(ApiFactory api) => _api = api;

    private static string NewRawKey() => $"sk_test_f05_{Guid.NewGuid():N}";

    private ApiKey AddKey(
        string keyHash,
        string status = "active",
        DateTime? expiresAt = null,
        DateTime? lastUsedAt = null)
    {
        var id = $"f05-key-{Guid.NewGuid():N}";
        var key = new ApiKey
        {
            Id = id,
            TenantId = ApiFactory.TenantA,
            MarketId = ApiFactory.MarketA,
            Name = $"F05 {id}",
            KeyHash = keyHash,
            LastFourChars = "0000",
            Status = status,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = expiresAt,
            LastUsedAt = lastUsedAt
        };

        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.ApiKeys.Add(key);
        db.SaveChanges();
        return key;
    }

    private DateTime? LastUsedAt(string id)
    {
        using var scope = _api.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>()
            .ApiKeys.AsNoTracking().Single(k => k.Id == id).LastUsedAt;
    }

    private async Task<HttpStatusCode> StatusWith(string rawKey)
        => (await _api.ClientWithKey(rawKey).GetAsync(Orders)).StatusCode;

    // ── Which keys authenticate ─────────────────────────────────────────────

    [Fact]
    public async Task AKeyStoredAsASha256Hash_Authenticates()
    {
        var raw = NewRawKey();
        AddKey(DataStore.HashApiKey(raw));

        Assert.Equal(HttpStatusCode.OK, await StatusWith(raw));
    }

    [Fact]
    public async Task AnUnknownKey_Is401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(NewRawKey()));
    }

    [Fact]
    public async Task ARevokedKey_Is401()
    {
        var raw = NewRawKey();
        AddKey(DataStore.HashApiKey(raw), status: "revoked");

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(raw));
    }

    /// <summary>The legacy seed format is the raw key in a "hash" column. It must not be a way in any more.</summary>
    [Fact]
    public async Task TheLegacyPlainTextFormat_NoLongerAuthenticates()
    {
        var raw = NewRawKey();
        AddKey("hash_of_" + raw);

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(raw));
    }

    /// <summary>
    /// Handing the stored value itself over as the key must not work either: only the key that hashes to the
    /// stored value is accepted, never the stored value.
    /// </summary>
    [Fact]
    public async Task TheStoredHashItself_IsNotAValidKey()
    {
        var raw = NewRawKey();
        var hash = DataStore.HashApiKey(raw);
        AddKey(hash);

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(hash));
    }

    [Fact]
    public async Task AnExpiredKey_Is401()
    {
        var raw = NewRawKey();
        AddKey(DataStore.HashApiKey(raw), expiresAt: DateTime.UtcNow.AddMinutes(-1));

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusWith(raw));
    }

    [Fact]
    public async Task AKeyThatExpiresInTheFuture_Authenticates()
    {
        var raw = NewRawKey();
        AddKey(DataStore.HashApiKey(raw), expiresAt: DateTime.UtcNow.AddDays(1));

        Assert.Equal(HttpStatusCode.OK, await StatusWith(raw));
    }

    // ── What the database holds ─────────────────────────────────────────────

    /// <summary>A freshly seeded database must not hold any key in the clear.</summary>
    [Fact]
    public void SeededKeys_AreStoredHashed_NotAsHashOfTheKey()
    {
        using var scope = _api.Services.CreateScope();
        var hashes = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>()
            .ApiKeys.AsNoTracking().Select(k => k.KeyHash).ToList();

        Assert.NotEmpty(hashes);
        Assert.DoesNotContain(hashes, h => h.StartsWith("hash_of_", StringComparison.Ordinal));
    }

    /// <summary>Hashing the seed keys must not have cost the demo, showcase and plugin their working keys.</summary>
    [Theory]
    [InlineData(PublicSeedKeys.DemoStore)]
    [InlineData(PublicSeedKeys.Online)]
    public async Task SeededKeys_StillAuthenticate(string seededKey)
    {
        Assert.Equal(HttpStatusCode.OK, await StatusWith(seededKey));
    }

    // ── LastUsedAt is bookkeeping, not a write per request ──────────────────

    [Fact]
    public async Task ANeverUsedKey_GetsItsFirstLastUsedAt()
    {
        var raw = NewRawKey();
        var key = AddKey(DataStore.HashApiKey(raw));

        await StatusWith(raw);

        var used = LastUsedAt(key.Id);
        Assert.NotNull(used);
        Assert.True(DateTime.UtcNow - used!.Value < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task AKeyUsedAMomentAgo_IsNotRewritten()
    {
        var raw = NewRawKey();
        var key = AddKey(DataStore.HashApiKey(raw), lastUsedAt: DateTime.UtcNow.AddMinutes(-1));
        var before = LastUsedAt(key.Id);

        await StatusWith(raw);
        await StatusWith(raw);

        Assert.Equal(before, LastUsedAt(key.Id));
    }

    [Fact]
    public async Task AKeyNotUsedForAWhile_GetsLastUsedAtRefreshed()
    {
        var raw = NewRawKey();
        var key = AddKey(DataStore.HashApiKey(raw), lastUsedAt: DateTime.UtcNow.AddHours(-1));

        await StatusWith(raw);

        var used = LastUsedAt(key.Id);
        Assert.True(DateTime.UtcNow - used!.Value < TimeSpan.FromMinutes(1));
    }
}
