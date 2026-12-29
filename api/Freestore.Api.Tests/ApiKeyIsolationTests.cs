using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F01: the market-scoped and tenant-level API-key endpoints took the market / tenant id from the URL
/// and never asked whose it was. That made the tenant check on the Markets endpoints worth little: a
/// backoffice login of one tenant could mint a live key for another tenant's market, then use that key
/// to read the other tenant's payment secret. Whoever can create a key bound to a tenant can act as it,
/// so these have to refuse a foreign tenant just like the endpoints the keys unlock.
/// <para>
/// 404, not 403, as everywhere else in this boundary: a refusal must not confirm that someone else's
/// market or tenant exists.
/// </para>
/// </summary>
[Collection("DataStore")]
public class ApiKeyIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public ApiKeyIsolationTests(ApiFactory api) => _api = api;

    private HttpClient AdminOf(string tenantId) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId);

    private static JsonContent NewKeyBody() => JsonContent.Create(new { name = "probe" });

    private static string MarketKeys(string marketId) => $"api/v1/markets/{marketId}/api-keys";
    private static string TenantKeys(string tenantId) => $"api/v1/admin/tenants/{tenantId}/api-keys";

    // ── market-scoped keys: a foreign tenant's market ────────────────────────

    /// <summary>The escalation itself: a key minted this way carries the foreign tenant's claim.</summary>
    [Fact]
    public async Task CreateMarketKey_ForAnotherTenantsMarket_Is404_AndMintsNothing()
    {
        var market = _api.AddMarket(ApiFactory.TenantB);
        var before = _api.CountApiKeys(ApiFactory.TenantB, market.Id);

        var response = await AdminOf(ApiFactory.TenantA).PostAsync(MarketKeys(market.Id), NewKeyBody());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(before, _api.CountApiKeys(ApiFactory.TenantB, market.Id));
    }

    [Fact]
    public async Task ListMarketKeys_ForAnotherTenantsMarket_Is404()
    {
        var market = _api.AddMarket(ApiFactory.TenantB);
        _api.AddApiKey(ApiFactory.TenantB, market.Id);

        var response = await AdminOf(ApiFactory.TenantA).GetAsync(MarketKeys(market.Id));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RevokeMarketKey_OfAnotherTenantsMarket_Is404_AndLeavesTheKeyActive()
    {
        var market = _api.AddMarket(ApiFactory.TenantB);
        var key = _api.AddApiKey(ApiFactory.TenantB, market.Id);

        var response = await AdminOf(ApiFactory.TenantA).DeleteAsync($"{MarketKeys(market.Id)}/{key.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("active", _api.ApiKeyStatus(key.Id));
    }

    // ── market-scoped keys: the owner and the superadmin still work ──────────

    [Fact]
    public async Task MarketKeys_ForTheCallersOwnTenant_CanBeListedCreatedAndRevoked()
    {
        var market = _api.AddMarket(ApiFactory.TenantB);
        var admin = AdminOf(ApiFactory.TenantB);

        var created = await admin.PostAsync(MarketKeys(market.Id), NewKeyBody());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var keyId = json.RootElement.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(MarketKeys(market.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{MarketKeys(market.Id)}/{keyId}")).StatusCode);
        Assert.Equal("revoked", _api.ApiKeyStatus(keyId));
    }

    [Fact]
    public async Task MarketKeys_SuperAdmin_CanMintForAnyTenantsMarket()
    {
        var market = _api.AddMarket(ApiFactory.TenantB);

        var response = await _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null).PostAsync(MarketKeys(market.Id), NewKeyBody());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ── tenant-level keys: a foreign tenant ──────────────────────────────────

    [Fact]
    public async Task CreateTenantKey_ForAnotherTenant_Is404_AndMintsNothing()
    {
        var before = _api.CountApiKeys(ApiFactory.TenantB, marketId: "");

        var response = await AdminOf(ApiFactory.TenantA).PostAsync(TenantKeys(ApiFactory.TenantB), NewKeyBody());

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(before, _api.CountApiKeys(ApiFactory.TenantB, marketId: ""));
    }

    [Fact]
    public async Task ListTenantKeys_ForAnotherTenant_Is404()
    {
        var response = await AdminOf(ApiFactory.TenantA).GetAsync(TenantKeys(ApiFactory.TenantB));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RevokeTenantKey_OfAnotherTenant_Is404_AndLeavesTheKeyActive()
    {
        var key = _api.AddApiKey(ApiFactory.TenantB, marketId: "");

        var response = await AdminOf(ApiFactory.TenantA).DeleteAsync($"{TenantKeys(ApiFactory.TenantB)}/{key.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("active", _api.ApiKeyStatus(key.Id));
    }

    // ── tenant-level keys: the owner and the superadmin still work ───────────

    [Fact]
    public async Task TenantKeys_ForTheCallersOwnTenant_CanBeListedCreatedAndRevoked()
    {
        var admin = AdminOf(ApiFactory.TenantB);

        var created = await admin.PostAsync(TenantKeys(ApiFactory.TenantB), NewKeyBody());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var keyId = json.RootElement.GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(TenantKeys(ApiFactory.TenantB))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"{TenantKeys(ApiFactory.TenantB)}/{keyId}")).StatusCode);
        Assert.Equal("revoked", _api.ApiKeyStatus(keyId));
    }

    [Fact]
    public async Task TenantKeys_SuperAdmin_CanMintForAnyTenant()
    {
        var response = await _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null).PostAsync(TenantKeys(ApiFactory.TenantB), NewKeyBody());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    /// <summary>A login naming no tenant (and not a superadmin) has access to nothing — fail closed.</summary>
    [Fact]
    public async Task LoginWithoutATenant_CannotMintKeys()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var noTenant = _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.NotFound, (await noTenant.PostAsync(MarketKeys(market.Id), NewKeyBody())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await noTenant.PostAsync(TenantKeys(ApiFactory.TenantA), NewKeyBody())).StatusCode);
    }
}
