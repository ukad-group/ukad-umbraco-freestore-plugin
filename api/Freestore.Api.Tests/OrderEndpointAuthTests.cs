using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Freestore.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F03: the order endpoints a storefront or backoffice drives must not answer anonymous callers,
/// must not cross tenants, and must never put a payment webhook secret on the wire. Driven over
/// HTTP through the real pipeline, because "401 for an anonymous caller" is a property of the
/// pipeline, not of the controller method.
/// </summary>
[Collection("DataStore")]
public class OrderEndpointAuthTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public OrderEndpointAuthTests(ApiFactory api) => _api = api;

    private static string Order(string id) => $"api/v1/orders/{id}";
    private static string Status(string id) => $"api/v1/orders/{id}/status";
    private static JsonContent SetStatus(string status) => JsonContent.Create(new { status });

    // ── the harness itself ───────────────────────────────────────────────────

    /// <summary>Everything below writes orders and keys. Prove that goes to a throwaway database.</summary>
    [Fact]
    public void Host_RunsOverItsOwnTemporaryDatabase()
    {
        _api.CreateClient();
        var configured = _api.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection");

        Assert.Equal($"Data Source={_api.DbPath}", configured);
        Assert.True(File.Exists(_api.DbPath));
    }

    // ── anonymous callers ────────────────────────────────────────────────────

    [Fact]
    public async Task GetOrder_Anonymous_Is401()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.CreateClient().GetAsync(Order(order.Id));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>The state check matters as much as the code: a 401 that still applied the change
    /// would be a lie.</summary>
    [Fact]
    public async Task UpdateStatus_Anonymous_Is401_AndLeavesTheOrderAlone()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.CreateClient().PutAsync(Status(order.Id), SetStatus("cancelled"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(order.Id)!.Status);
    }

    // ── another tenant's key ─────────────────────────────────────────────────
    // 404, not 403: the answer must not confirm that someone else's order id exists.

    [Fact]
    public async Task GetOrder_KeyOfAnotherTenant_Is404()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).GetAsync(Order(order.Id));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UpdateStatus_KeyOfAnotherTenant_Is404_AndLeavesTheOrderAlone()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).PutAsync(Status(order.Id), SetStatus("cancelled"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(order.Id)!.Status);
    }

    /// <summary>PUT /orders/{id} was already authenticated, but any key could rebuild any tenant's
    /// unpaid order.</summary>
    [Fact]
    public async Task UpdateOrder_KeyOfAnotherTenant_Is404()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB)
            .PutAsync(Order(order.Id), JsonContent.Create(new { sessionId = "any-session" }));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>Starting a payment spends against the order's market's gateway credentials.</summary>
    [Fact]
    public async Task CreatePayment_KeyOfAnotherTenant_Is404()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).PostAsync($"{Order(order.Id)}/payment", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── the owner still works ────────────────────────────────────────────────
    // Showcase, the sample site and the plugin all call these with their own tenant's key.

    [Fact]
    public async Task GetOrder_KeyOfTheOrdersTenant_Is200_AndCarriesNoWebhookSecret()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(Order(order.Id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(order.Id, body);
        Assert.Contains(order.Customer.Email, body);
        AssertNoSecret(body, order.Id);
    }

    [Fact]
    public async Task UpdateStatus_KeyOfTheOrdersTenant_Works()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PutAsync(Status(order.Id), SetStatus("cancelled"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("cancelled", _api.ReadOrder(order.Id)!.Status);
        AssertNoSecret(await response.Content.ReadAsStringAsync(), order.Id);
    }

    [Fact]
    public async Task UpdateStatus_BlankStatus_Is400_AndLeavesTheOrderAlone()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PutAsync(Status(order.Id), SetStatus("  "));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(order.Id)!.Status);
    }

    /// <summary>D05 over the real pipeline: the lifecycle refusal is a 409 a client can read, and the
    /// order is exactly as it was (a cancelled order must not come back as paid).</summary>
    [Fact]
    public async Task UpdateStatus_CancelledOrderBackToPaid_Is409_AndLeavesTheOrderAlone()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);
        var client = _api.ClientWithKey(ApiFactory.KeyTenantA);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(Status(order.Id), SetStatus("cancelled"))).StatusCode);

        var response = await client.PutAsync(Status(order.Id), SetStatus("paid"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("final", await response.Content.ReadAsStringAsync());
        Assert.Equal("cancelled", _api.ReadOrder(order.Id)!.Status);
    }

    [Fact]
    public async Task UpdateStatus_StatusTheStoreDoesNotHave_Is400_AndLeavesTheOrderAlone()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PutAsync(Status(order.Id), SetStatus("teleported"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("pending", _api.ReadOrder(order.Id)!.Status);
    }

    [Fact]
    public async Task GetOrder_UnknownId_Is404()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(Order("no-such-order"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── the list ─────────────────────────────────────────────────────────────

    /// <summary>The list serialises the same entity, so it leaked the secret of every order it
    /// returned.</summary>
    [Fact]
    public async Task ListOrders_CarryNoWebhookSecret()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA, ApiFactory.TenantA).GetAsync("api/v1/orders?pageSize=200");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(order.Id, body);
        AssertNoSecret(body, order.Id);
    }

    /// <summary>Without the header the list used to be unfiltered: every tenant's orders.</summary>
    [Fact]
    public async Task ListOrders_WithoutTenantHeader_IsStillScopedToTheKeysTenant()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);
        var theirs = _api.AddOrder(ApiFactory.TenantB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync("api/v1/orders?pageSize=200");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ids = await OrderIds(response);
        Assert.Contains(mine.Id, ids);
        Assert.DoesNotContain(theirs.Id, ids);
    }

    [Fact]
    public async Task ListOrders_AskingForAnotherTenantsHeader_Is403()
    {
        _api.AddOrder(ApiFactory.TenantB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA, tenantHeader: ApiFactory.TenantB).GetAsync("api/v1/orders");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ── backoffice JWT callers ───────────────────────────────────────────────

    [Fact]
    public async Task Superadmin_ReadsAnyTenantsOrder_AndListsAcrossTenants()
    {
        var a = _api.AddOrder(ApiFactory.TenantA);
        var b = _api.AddOrder(ApiFactory.TenantB);
        var client = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Order(a.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Order(b.Id))).StatusCode);

        var ids = await OrderIds(await client.GetAsync("api/v1/orders?pageSize=200"));
        Assert.Contains(a.Id, ids);
        Assert.Contains(b.Id, ids);
    }

    [Fact]
    public async Task TenantAdmin_ReadsOnlyTheirOwnTenantsOrders()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);
        var theirs = _api.AddOrder(ApiFactory.TenantB);
        var client = _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Order(mine.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Order(theirs.Id))).StatusCode);
    }

    /// <summary>A signed-in user who is neither a superadmin nor bound to a tenant has no business
    /// with any tenant's order. Failing closed beats guessing.</summary>
    [Fact]
    public async Task UserWithoutATenant_ThatIsNotSuperadmin_ReadsNothing()
    {
        var order = _api.AddOrder(ApiFactory.TenantA);
        var client = _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Order(order.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("api/v1/orders")).StatusCode);
    }

    // ── the token AuthController really issues ───────────────────────────────
    // Every other JWT test here signs its own token, so they would stay green if AuthController
    // renamed or dropped a claim while production admins lost every order. These two log in.

    [Fact]
    public async Task TenantAdmin_LoggedInThroughTheRealLogin_ReadsOnlyTheirOwnTenantsOrders()
    {
        var mine = _api.AddOrder(ApiFactory.TenantA);
        var theirs = _api.AddOrder(ApiFactory.TenantB);
        var client = await LoggedInClient("admin@demostore.com"); // the seeded tenant-a admin

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Order(mine.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Order(theirs.Id))).StatusCode);
    }

    [Fact]
    public async Task Superadmin_LoggedInThroughTheRealLogin_ReadsAnyTenantsOrder()
    {
        var theirs = _api.AddOrder(ApiFactory.TenantB);
        var client = await LoggedInClient("admin@platform.com");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Order(theirs.Id))).StatusCode);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>Signs in with a seeded demo account (the local-development default; the tests never
    /// configure Admin:Email) and carries the token the API handed back.</summary>
    private async Task<HttpClient> LoggedInClient(string email)
    {
        var client = _api.CreateClient();
        var login = await client.PostAsJsonAsync("api/v1/auth/login", new { email, password = "password123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.RootElement.GetProperty("token").GetString());
        return client;
    }

    /// <summary>Neither the property name nor the value — a renamed or nested copy would still be a leak.</summary>
    private static void AssertNoSecret(string body, string orderId)
    {
        Assert.DoesNotContain("paymentWebhookSecret", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ApiFactory.SecretOf(orderId), body);
    }

    private static async Task<List<string>> OrderIds(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("orders").EnumerateArray()
            .Select(o => o.GetProperty("id").GetString()!)
            .ToList();
    }
}
