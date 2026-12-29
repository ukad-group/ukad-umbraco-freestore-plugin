using System.Net;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// The 404 body <c>{ "error": "&lt;thing&gt; not found" }</c> is part of what clients receive — the admin
/// UI shows <c>error</c> when a call fails. A shared helper builds it now (<c>NotFoundError</c>), so these pin
/// the exact text and shape, one request per call site family; a refactor must not change what goes on the wire.
/// A missing thing and a thing the caller may not touch answer alike, so both are pinned.
/// </summary>
[Collection("DataStore")]
public class NotFoundBodyTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public NotFoundBodyTests(ApiFactory api) => _api = api;

    private HttpClient AdminOf(string tenantId) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId);

    private static async Task AssertErrorBody(HttpResponseMessage response, string expectedError)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedError, json.RootElement.GetProperty("error").GetString());
        Assert.Single(json.RootElement.EnumerateObject()); // nothing but "error"
    }

    // ── market-scoped API keys ───────────────────────────────────────────────

    [Fact]
    public async Task MarketKeys_MissingMarket() =>
        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).GetAsync("api/v1/markets/no-such-market/api-keys"), "Market not found");

    [Fact]
    public async Task MarketKeys_ForeignMarket_AnswersLikeAMissingOne()
    {
        var foreign = _api.AddMarket(ApiFactory.TenantB);

        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).GetAsync($"api/v1/markets/{foreign.Id}/api-keys"), "Market not found");
    }

    [Fact]
    public async Task MarketKeys_RevokeMissingKey()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).DeleteAsync($"api/v1/markets/{market.Id}/api-keys/no-such-key"), "API key not found");
    }

    // ── tenant-level API keys ────────────────────────────────────────────────

    [Fact]
    public async Task TenantKeys_MissingTenant() =>
        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).GetAsync("api/v1/admin/tenants/no-such-tenant/api-keys"), "Tenant not found");

    [Fact]
    public async Task TenantKeys_ForeignTenant_AnswersLikeAMissingOne() =>
        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).GetAsync($"api/v1/admin/tenants/{ApiFactory.TenantB}/api-keys"), "Tenant not found");

    [Fact]
    public async Task TenantKeys_RevokeMissingKey() =>
        await AssertErrorBody(await AdminOf(ApiFactory.TenantA).DeleteAsync($"api/v1/admin/tenants/{ApiFactory.TenantA}/api-keys/no-such-key"), "API key not found");

    // ── order statuses (scoped by X-Tenant-ID / X-Market-ID) ─────────────────

    [Fact]
    public async Task OrderStatus_Missing()
    {
        var client = _api.ClientWithKey(ApiFactory.KeyTenantA, tenantHeader: ApiFactory.TenantA);
        client.DefaultRequestHeaders.Add("X-Market-ID", "market-1");

        await AssertErrorBody(await client.GetAsync("api/v1/order-statuses/no-such-status"), "Order status not found");
    }
}
