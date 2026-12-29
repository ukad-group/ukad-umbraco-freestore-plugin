using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F44 + F04: the discounts API took no authentication and trusted <c>X-Tenant-ID</c> / <c>X-Market-ID</c>
/// as sent, so anyone on the internet could list, create, rewrite or delete any tenant's discount codes —
/// and an update copied the whole body over the stored row, tenant included, so a discount could be moved
/// into another tenant.
/// <para>
/// Now: a caller must authenticate (a backoffice login or an API key, as for products); a by-id route
/// answers 404 for another tenant's discount, like a missing one; naming another tenant in the header is 403;
/// an update keeps the stored tenant and store whatever the body says. Driven over HTTP through the real
/// pipeline; every refused case also checks nothing was stored, changed or deleted.
/// </para>
/// </summary>
[Collection("DataStore")]
public class DiscountsIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public DiscountsIsolationTests(ApiFactory api) => _api = api;

    private const string Body = """{"code":"HIJACK","name":"hijacked","type":"percentage","value":50}""";

    // (label, method, route, JSON body, needs a discount id)
    private static readonly (string Label, string Method, string Route, string? Body, bool ById)[] Routes =
    [
        ("list discounts",  "GET",    "",      null, false),
        ("get discount",    "GET",    "/{id}", null, true),
        ("update discount", "PUT",    "/{id}", Body, true),
        ("delete discount", "DELETE", "/{id}", null, true),
        ("create discount", "POST",   "",      Body, false),
    ];

    public static IEnumerable<object[]> AllRoutes() => Routes.Select(r => new object[] { r.Label, r.Method, r.Route, r.Body!, r.ById });
    public static IEnumerable<object[]> ByIdRoutes() => Routes.Where(r => r.ById).Select(r => new object[] { r.Label, r.Method, r.Route, r.Body!, r.ById });

    private static HttpRequestMessage Request(string method, string route, string? body, string? id, string? tenant, string? market)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "api/v1/discounts" + route.Replace("{id}", id));
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (tenant != null) request.Headers.Add("X-Tenant-ID", tenant);
        if (market != null) request.Headers.Add("X-Market-ID", market);
        return request;
    }

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);
    private HttpClient SuperAdmin() => _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

    // ── no credential at all (F44) ───────────────────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task Anonymous_IsRefused_AndLeavesTheDiscountAlone(string label, string method, string route, string? body, bool byId)
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);
        var before = _api.SnapshotDiscount(discount.Id);
        var count = _api.AllDiscounts().Count;

        var response = await _api.CreateClient().SendAsync(Request(method, route, body, discount.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{label}: expected 401, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotDiscount(discount.Id));
        Assert.Equal(count, _api.AllDiscounts().Count);
    }

    // ── another tenant's discount by id ──────────────────────────────────────

    [Theory]
    [MemberData(nameof(ByIdRoutes))]
    public async Task BackofficeLoginOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string route, string? body, bool byId)
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);
        var before = _api.SnapshotDiscount(discount.Id);

        var response = await LoginOf(ApiFactory.TenantB).SendAsync(Request(method, route, body, discount.Id, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotDiscount(discount.Id));
    }

    [Theory]
    [MemberData(nameof(ByIdRoutes))]
    public async Task ApiKeyOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string route, string? body, bool byId)
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);
        var before = _api.SnapshotDiscount(discount.Id);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).SendAsync(Request(method, route, body, discount.Id, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotDiscount(discount.Id));
    }

    /// <summary>A login that names no tenant and isn't a superadmin has access to nothing — fail closed.</summary>
    [Fact]
    public async Task BackofficeLoginWithoutATenant_Is404_ByIdAnd403InTheList()
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);
        var login = _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.NotFound, (await login.SendAsync(Request("GET", "/{id}", null, discount.Id, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await login.SendAsync(Request("GET", "", null, null, ApiFactory.TenantA, ApiFactory.MarketA))).StatusCode);
    }

    // ── naming another tenant (or store) in the headers ──────────────────────

    [Fact]
    public async Task List_NamingAnotherTenantInTheHeader_Is403()
    {
        _api.AddDiscount(ApiFactory.TenantB); // something to leak

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request("GET", "", null, null, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Create_NamingAnotherTenantInTheHeader_Is403_AndCreatesNothing()
    {
        var count = _api.AllDiscounts().Count;

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request("POST", "", Body, null, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(count, _api.AllDiscounts().Count);
    }

    /// <summary>Its own tenant, but a store that belongs to someone else.</summary>
    [Fact]
    public async Task Create_IntoAnotherTenantsMarket_Is403_AndCreatesNothing()
    {
        var count = _api.AllDiscounts().Count;

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request("POST", "", Body, null, ApiFactory.TenantA, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(count, _api.AllDiscounts().Count);
    }

    // ── an update cannot move a discount ─────────────────────────────────────

    /// <summary>The body used to be copied over the stored row wholesale — tenant and store included.</summary>
    [Fact]
    public async Task Update_KeepsTheStoredTenantAndMarket_WhateverTheBodySays()
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);

        var moved = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(
            "PUT", "/{id}", $$"""{"code":"MOVED","name":"moved","type":"percentage","value":5,"tenantId":"{{ApiFactory.TenantB}}","marketId":"{{ApiFactory.MarketB}}"}""",
            discount.Id, ApiFactory.TenantA, ApiFactory.MarketA));
        var bare = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(
            "PUT", "/{id}", """{"code":"BARE","name":"bare","type":"percentage","value":6}""",
            discount.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bare.StatusCode);
        var stored = _api.AllDiscounts().Single(d => d.Id == discount.Id);
        Assert.Equal(ApiFactory.TenantA, stored.TenantId);
        Assert.Equal(ApiFactory.MarketA, stored.MarketId);
        Assert.Equal("BARE", stored.Code); // the edit itself still applied
    }

    // ── the owner and the superadmin still work ──────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfTheDiscountsTenant_Succeeds(string label, string method, string route, string? body, bool byId)
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);

        var response = await LoginOf(ApiFactory.TenantA).SendAsync(Request(method, route, body, discount.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task ApiKeyOfTheDiscountsTenant_Succeeds(string label, string method, string route, string? body, bool byId)
    {
        var discount = _api.AddDiscount(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(method, route, body, discount.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Fact]
    public async Task List_ReturnsTheCallersOwnDiscounts_AndNotAnotherTenants()
    {
        var own = _api.AddDiscount(ApiFactory.TenantA);
        var foreign = _api.AddDiscount(ApiFactory.TenantB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request("GET", "", null, null, null, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = json.RootElement.EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToList();
        Assert.Contains(own.Id, ids);
        Assert.DoesNotContain(foreign.Id, ids);
    }

    /// <summary>A caller that sends no tenant header is taken to mean its own, so the discount is not stored without a tenant.</summary>
    [Fact]
    public async Task Create_WithoutATenantHeader_UsesTheCallersTenant()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request("POST", "", Body, null, null, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(ApiFactory.TenantA, json.RootElement.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task SuperAdmin_ReachesAnyTenantsDiscount()
    {
        var discount = _api.AddDiscount(ApiFactory.TenantB);

        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().SendAsync(Request("GET", "/{id}", null, discount.Id, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().SendAsync(Request("GET", "", null, null, ApiFactory.TenantB, ApiFactory.MarketB))).StatusCode);
    }
}
