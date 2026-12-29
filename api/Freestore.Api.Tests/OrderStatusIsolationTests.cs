using System.Net;
using System.Text;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F04: a store's order statuses belong to one tenant. Every request names its scope in
/// <c>X-Tenant-ID</c> + <c>X-Market-ID</c> and the controller filtered on exactly what was sent, so any
/// API key or backoffice login could list, rewrite or delete another tenant's statuses (or reset a store's
/// defaults) just by writing that tenant's id in the header.
/// <para>
/// The headers stay mandatory (400 without them — that contract is not changing). What changes is that
/// the tenant they name must be the caller's: naming another one is 403, like asking a list for another
/// tenant's data elsewhere. A foreign tenant's status id with the caller's own headers was already 404,
/// and is pinned here so it stays that way.
/// </para>
/// <para>
/// Driven over HTTP through the real pipeline; every refused case also checks nothing was stored,
/// changed or deleted.
/// </para>
/// </summary>
[Collection("DataStore")]
public class OrderStatusIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public OrderStatusIsolationTests(ApiFactory api) => _api = api;

    // (label, method, route after /order-statuses, JSON body, needs a status id, API key allowed)
    // Reset-defaults is AdminOnly — a backoffice JWT only.
    private static readonly (string Label, string Method, string Route, string? Body, bool ById, bool KeyAllowed)[] Routes =
    [
        ("list statuses",    "GET",    "",               null,                       false, true),
        ("list active",      "GET",    "/active",        null,                       false, true),
        ("get status",       "GET",    "/{id}",          null,                       true,  true),
        ("update status",    "PUT",    "/{id}",          """{"name":"hijacked"}""",  true,  true),
        ("delete status",    "DELETE", "/{id}",          null,                       true,  true),
        ("create status",    "POST",   "",               """{"name":"Planted","code":"f04-planted"}""", false, true),
        ("reset defaults",   "POST",   "/reset-defaults", null,                      false, false),
    ];

    public static IEnumerable<object[]> AllRoutes() => Routes.Select(r => new object[] { r.Label, r.Method, r.Route, r.Body!, r.ById });
    public static IEnumerable<object[]> KeyRoutes() => Routes.Where(r => r.KeyAllowed).Select(r => new object[] { r.Label, r.Method, r.Route, r.Body!, r.ById });

    private static HttpRequestMessage Request(string method, string route, string? body, string? id, string? tenant, string? market)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "api/v1/order-statuses" + route.Replace("{id}", id));
        if (body != null)
        {
            // a fresh code each call, so "create" cannot collide with an earlier test's row
            body = body.Replace("f04-planted", $"f04-planted-{Guid.NewGuid():N}");
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        if (tenant != null) request.Headers.Add("X-Tenant-ID", tenant);
        if (market != null) request.Headers.Add("X-Market-ID", market);
        return request;
    }

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);

    private int StatusesOf(string tenant, string market) => _api.AllOrderStatuses().Count(s => s.TenantId == tenant && s.MarketId == market);

    // ── naming another tenant in the headers ─────────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLogin_NamingAnotherTenant_Is403_AndLeavesItsStatusesAlone(string label, string method, string route, string? body, bool byId)
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantB);
        var before = _api.SnapshotOrderStatus(status.Id);
        var count = StatusesOf(ApiFactory.TenantB, ApiFactory.MarketB);

        var response = await LoginOf(ApiFactory.TenantA)
            .SendAsync(Request(method, route, body, status.Id, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: expected 403, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotOrderStatus(status.Id));
        Assert.Equal(count, StatusesOf(ApiFactory.TenantB, ApiFactory.MarketB));
    }

    [Theory]
    [MemberData(nameof(KeyRoutes))]
    public async Task ApiKey_NamingAnotherTenant_Is403_AndLeavesItsStatusesAlone(string label, string method, string route, string? body, bool byId)
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantB);
        var before = _api.SnapshotOrderStatus(status.Id);
        var count = StatusesOf(ApiFactory.TenantB, ApiFactory.MarketB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request(method, route, body, status.Id, ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{label}: expected 403, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotOrderStatus(status.Id));
        Assert.Equal(count, StatusesOf(ApiFactory.TenantB, ApiFactory.MarketB));
    }

    /// <summary>A login that names no tenant and isn't a superadmin has access to nothing — fail closed.</summary>
    [Fact]
    public async Task BackofficeLoginWithoutATenant_Is403()
    {
        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null)
            .SendAsync(Request("GET", "", null, null, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ── a foreign status id behind the caller's own headers: already 404, pinned ──

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task AnotherTenantsStatusId_WithTheCallersOwnHeaders_Is404_AndLeavesItAlone(string method)
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantB);
        var before = _api.SnapshotOrderStatus(status.Id);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(
            method, "/{id}", method == "PUT" ? """{"name":"hijacked"}""" : null, status.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(before, _api.SnapshotOrderStatus(status.Id));
    }

    // ── its own tenant, but a store that belongs to someone else ─────────────
    // Rows and ids are built from the header (reset-defaults mints "status-{market}-{code}"), so naming
    // another tenant's store would collide with — or pollute — theirs.

    [Fact]
    public async Task Create_IntoAnotherTenantsMarket_Is403_AndCreatesNothing()
    {
        var count = StatusesOf(ApiFactory.TenantA, ApiFactory.MarketB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(
            "POST", "", """{"name":"Planted","code":"f04-planted"}""", null, ApiFactory.TenantA, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(count, StatusesOf(ApiFactory.TenantA, ApiFactory.MarketB));
    }

    [Fact]
    public async Task ResetDefaults_ForAnotherTenantsMarket_Is403_AndCreatesNothing()
    {
        var all = _api.AllOrderStatuses().Count;

        var response = await LoginOf(ApiFactory.TenantA).SendAsync(Request(
            "POST", "/reset-defaults", null, null, ApiFactory.TenantA, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(all, _api.AllOrderStatuses().Count);
    }

    // ── the contract that stays ──────────────────────────────────────────────

    [Fact]
    public async Task MissingHeaders_StillAnswer400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request("GET", "", null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request("GET", "", null, null, ApiFactory.TenantA, null))).StatusCode);
    }

    // ── the owner and the superadmin still work ──────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfTheStatusesTenant_Succeeds(string label, string method, string route, string? body, bool byId)
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantA);

        var response = await LoginOf(ApiFactory.TenantA)
            .SendAsync(Request(method, route, body, status.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(KeyRoutes))]
    public async Task ApiKeyOfTheStatusesTenant_Succeeds(string label, string method, string route, string? body, bool byId)
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request(method, route, body, status.Id, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Fact]
    public async Task SuperAdmin_ReachesAnyTenantsStatuses()
    {
        var status = _api.AddOrderStatus(ApiFactory.TenantB);
        var superAdmin = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null); // a superadmin carries no tenant

        Assert.Equal(HttpStatusCode.OK, (await superAdmin.SendAsync(Request("GET", "/{id}", null, status.Id, ApiFactory.TenantB, ApiFactory.MarketB))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await superAdmin.SendAsync(Request("GET", "", null, null, ApiFactory.TenantB, ApiFactory.MarketB))).StatusCode);
    }
}
