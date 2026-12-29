using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// /api/v1/admin/orders is "AdminOnly", which only means a signed-in backoffice user — the policy
/// never looked at the caller's tenant. These pin that a tenant admin stays inside their own tenant
/// (a superadmin does not), including the verbatim import/upsert, whose delete-then-add replace could
/// otherwise erase another tenant's order by id.
/// </summary>
[Collection("DataStore")]
public class AdminOrderEndpointTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public AdminOrderEndpointTests(ApiFactory api) => _api = api;

    private HttpClient TenantAAdmin() => _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA);

    private static string Admin(string id = "") => string.IsNullOrEmpty(id) ? "api/v1/admin/orders" : $"api/v1/admin/orders/{id}";
    private static JsonContent SetStatus(string status) => JsonContent.Create(new { status });

    private static JsonContent ImportBody(string id, string tenantId, string status = "completed") => JsonContent.Create(new
    {
        id,
        tenantId,
        marketId = tenantId == ApiFactory.TenantA ? "market-1" : "market-4",
        orderNumber = $"HIST-{id[^6..]}",
        status,
        total = 10m
    });

    // ── only backoffice users ────────────────────────────────────────────────

    [Fact]
    public async Task AdminEndpoints_RejectApiKeys()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(Admin(order.Id));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ── reads ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetOrder_OfAnotherTenant_Is404()
    {
        var theirs = _api.AddOrder(ApiFactory.TenantB);

        Assert.Equal(HttpStatusCode.NotFound, (await TenantAAdmin().GetAsync(Admin(theirs.Id))).StatusCode);
    }

    /// <summary>The admin endpoints serialise the same entity, so they had the same secret leak.</summary>
    [Fact]
    public async Task GetOrder_OwnTenant_Is200_WithoutTheWebhookSecret()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);

        var response = await TenantAAdmin().GetAsync(Admin(mine.Id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("paymentWebhookSecret", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ApiFactory.SecretOf(mine.Id), body);
    }

    [Fact]
    public async Task List_IsPinnedToTheAdminsTenant()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);
        var theirs = _api.AddOrder(ApiFactory.TenantB);

        var response = await TenantAAdmin().GetAsync(Admin());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = await Ids(response);
        Assert.Contains(mine.Id, ids);
        Assert.DoesNotContain(theirs.Id, ids);
    }

    [Fact]
    public async Task List_AskingForAnotherTenant_Is403()
    {
        var response = await TenantAAdmin().GetAsync($"{Admin()}?tenantId={ApiFactory.TenantB}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Superadmin_ListsAcrossTenants_AndMayFilterByTenant()
    {
        var a = _api.AddOrder(ApiFactory.TenantA);
        var b = _api.AddOrder(ApiFactory.TenantB);
        var client = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

        var all = await Ids(await client.GetAsync(Admin()));
        Assert.Contains(a.Id, all);
        Assert.Contains(b.Id, all);

        var onlyB = await Ids(await client.GetAsync($"{Admin()}?tenantId={ApiFactory.TenantB}"));
        Assert.Contains(b.Id, onlyB);
        Assert.DoesNotContain(a.Id, onlyB);
    }

    /// <summary>Not a superadmin and bound to no tenant: nothing to show, rather than everything.</summary>
    [Fact]
    public async Task AdminWithoutATenant_SeesNothing()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);
        var client = _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Admin(order.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Admin())).StatusCode);
    }

    // ── status ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task UpdateStatus_OfAnotherTenantsOrder_Is404_AndLeavesItAlone()
    {
        var theirs = _api.AddOrder(ApiFactory.TenantB);

        var response = await TenantAAdmin().PutAsync(Admin($"{theirs.Id}/status"), SetStatus("cancelled"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(theirs.Id)!.Status);
    }

    [Fact]
    public async Task UpdateStatus_OwnOrder_Works()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);

        var response = await TenantAAdmin().PutAsync(Admin($"{mine.Id}/status"), SetStatus("cancelled"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("cancelled", _api.ReadOrder(mine.Id)!.Status);
    }

    [Fact]
    public async Task UpdateStatus_BlankStatus_Is400_AndLeavesTheOrderAlone()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);

        var response = await TenantAAdmin().PutAsync(Admin($"{mine.Id}/status"), SetStatus(" "));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(mine.Id)!.Status);
    }

    // ── verbatim import / upsert ─────────────────────────────────────────────

    [Fact]
    public async Task Import_OwnTenant_Is201()
    {
        var id = $"hist-{Guid.NewGuid():N}";

        var response = await TenantAAdmin().PostAsync(Admin(), ImportBody(id, ApiFactory.TenantA));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(ApiFactory.TenantA, _api.ReadOrder(id)!.TenantId);
    }

    [Fact]
    public async Task Import_ForAnotherTenant_Is403_AndWritesNothing()
    {
        var id = $"hist-{Guid.NewGuid():N}";

        var response = await TenantAAdmin().PostAsync(Admin(), ImportBody(id, ApiFactory.TenantB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_api.ReadOrder(id));
    }

    /// <summary>The replace deletes whatever holds the id. Aimed at another tenant's order it must
    /// not touch it — even when the body claims the caller's own tenant.</summary>
    [Fact]
    public async Task Upsert_OverAnotherTenantsOrder_Is404_AndLeavesItIntact()
    {
        var theirs = _api.AddOrder(ApiFactory.TenantB);

        var response = await TenantAAdmin().PutAsync(Admin(theirs.Id), ImportBody(theirs.Id, ApiFactory.TenantA, status: "completed"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var untouched = _api.ReadOrder(theirs.Id)!;
        Assert.Equal(ApiFactory.TenantB, untouched.TenantId);
        Assert.Equal("pending", untouched.Status);
        Assert.Equal(ApiFactory.SecretOf(theirs.Id), untouched.PaymentWebhookSecret);
    }

    [Fact]
    public async Task Upsert_ForAnotherTenant_Is403()
    {
        var id = $"hist-{Guid.NewGuid():N}";

        var response = await TenantAAdmin().PutAsync(Admin(id), ImportBody(id, ApiFactory.TenantB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_api.ReadOrder(id));
    }

    [Fact]
    public async Task Upsert_OverOwnOrder_Replaces()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);

        var response = await TenantAAdmin().PutAsync(Admin(mine.Id), ImportBody(mine.Id, ApiFactory.TenantA, status: "completed"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("completed", _api.ReadOrder(mine.Id)!.Status);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>The admin list answers a bare array, unlike /orders which wraps it.</summary>
    private static async Task<List<string>> Ids(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(o => o.GetProperty("id").GetString()!).ToList();
    }
}
