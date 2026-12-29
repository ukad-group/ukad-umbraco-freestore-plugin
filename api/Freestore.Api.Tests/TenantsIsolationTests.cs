using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F04: a tenant is its own boundary, and nobody may read, edit or deactivate another one. The controller
/// is <c>AdminOnly</c> — any backoffice login — and checked nothing else, so a tenant admin could list
/// every tenant, rewrite another's contact details, or switch it off.
/// <para>
/// Rules, as for every other tenant-bound resource (D03): another tenant's id answers 404 like a missing
/// one; the list shows only the caller's own tenant; a superadmin is unrestricted; a login that names no
/// tenant has access to nothing. Creating a tenant is the one action with no existing tenant to compare
/// against, so it is a superadmin's alone — otherwise any login could mint tenants.
/// </para>
/// Every case gets its own tenant, and every "refused" case also checks the stored row did not change.
/// </summary>
[Collection("DataStore")]
public class TenantsIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public TenantsIsolationTests(ApiFactory api) => _api = api;

    private static readonly (string Label, string Method, string Suffix, string? Body)[] Routes =
    [
        ("get tenant",        "GET",    "",             null),
        ("update tenant",     "PUT",    "",             """{"displayName":"hijacked"}"""),
        ("deactivate tenant", "DELETE", "",             null),
        ("reactivate tenant", "POST",   "/reactivate",  null),
    ];

    public static IEnumerable<object[]> AllRoutes() => Routes.Select(r => new object[] { r.Label, r.Method, r.Suffix, r.Body! });

    private static HttpRequestMessage Request(string method, string tenantId, string suffix, string? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"api/v1/admin/tenants/{tenantId}{suffix}");
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);
    private HttpClient SuperAdmin() => _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

    // ── another tenant ───────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string suffix, string? body)
    {
        var tenant = _api.AddTenant();
        var before = _api.SnapshotTenant(tenant.Id);

        var response = await LoginOf(ApiFactory.TenantB).SendAsync(Request(method, tenant.Id, suffix, body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotTenant(tenant.Id));
    }

    /// <summary>A login that names no tenant and isn't a superadmin has access to nothing — fail closed.</summary>
    [Fact]
    public async Task BackofficeLoginWithoutATenant_Is404()
    {
        var tenant = _api.AddTenant();

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync($"api/v1/admin/tenants/{tenant.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── the owner and the superadmin still work ──────────────────────────────

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfTheTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var tenant = _api.AddTenant();

        var response = await LoginOf(tenant.Id).SendAsync(Request(method, tenant.Id, suffix, body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Fact]
    public async Task SuperAdmin_ReachesAnyTenant()
    {
        var tenant = _api.AddTenant();

        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().SendAsync(Request("GET", tenant.Id, "", null))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().SendAsync(Request("PUT", tenant.Id, "", """{"displayName":"renamed"}"""))).StatusCode);
    }

    // ── listing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_BackofficeLogin_SeesOnlyItsOwnTenant()
    {
        var own = _api.AddTenant();
        _api.AddTenant(); // something foreign to leak

        var response = await LoginOf(own.Id).GetAsync("api/v1/admin/tenants?limit=1000");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (ids, total) = await ReadList(response);
        Assert.Equal(new[] { own.Id }, ids);
        Assert.Equal(1, total);
    }

    [Fact]
    public async Task List_LoginWithoutATenant_Is403()
    {
        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync("api/v1/admin/tenants?limit=1000");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task List_SuperAdmin_SeesEveryTenant()
    {
        _api.AddTenant();

        var (ids, total) = await ReadList(await SuperAdmin().GetAsync("api/v1/admin/tenants?limit=1000"));

        Assert.Equal(_api.AllTenants().Count, total);
        Assert.Equal(total, ids.Count);
    }

    /// <summary>The controller is AdminOnly (a login, not a key), and that did not change.</summary>
    [Fact]
    public async Task List_ApiKey_IsRefused()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync("api/v1/admin/tenants");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<(List<string> Ids, int Total)> ReadList(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = json.RootElement.GetProperty("data").EnumerateArray().Select(t => t.GetProperty("id").GetString()!).ToList();
        return (ids, json.RootElement.GetProperty("total").GetInt32());
    }

    // ── creating ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_ByATenantAdmin_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await LoginOf(ApiFactory.TenantA).PostAsync("api/v1/admin/tenants",
            new StringContent($$"""{"id":"{{id}}","name":"planted","displayName":"Planted"}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_api.SnapshotTenant(id));
    }

    [Fact]
    public async Task Create_BySuperAdmin_Succeeds()
    {
        var id = $"f04-created-{Guid.NewGuid():N}";

        var response = await SuperAdmin().PostAsync("api/v1/admin/tenants",
            new StringContent($$"""{"id":"{{id}}","name":"created","displayName":"Created"}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(_api.SnapshotTenant(id));
    }
}
