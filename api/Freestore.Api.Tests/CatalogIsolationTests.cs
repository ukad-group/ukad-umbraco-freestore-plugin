using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F04: products and categories belong to one tenant, and nobody may read or change them from another.
/// Before this, the list filtered on whatever <c>X-Tenant-ID</c> / <c>tenantId</c> the client sent (and on
/// nothing when it sent none), and every by-id route trusted the id in the URL — so any API key or
/// backoffice login could read, rewrite or delete another tenant's catalog. The boundary is the tenant
/// (D03), not the market: a key serves every store of its own tenant.
/// <para>
/// Driven over HTTP through the real pipeline, because who may call what is decided by the
/// authentication schemes and policies, not by the controller method. Every case gets its own rows, and
/// every "refused" case also checks the stored row did not change — a 404 that still applied the write
/// would be a lie. Bodies are valid for their model: an invalid one would be answered 400 before the
/// action runs, which would hide a missing tenant check behind the wrong status.
/// </para>
/// </summary>
[Collection("DataStore")]
public class CatalogIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public CatalogIsolationTests(ApiFactory api) => _api = api;

    // (label, method, route after the id, JSON body)
    private static readonly (string Label, string Method, string Suffix, string? Body)[] ProductRoutes =
    [
        ("get product",         "GET",    "",                    null),
        ("update product",      "PUT",    "",                    """{"name":"hijacked","price":1}"""),
        ("delete product",      "DELETE", "",                    null),
        ("hard-delete product", "DELETE", "/permanent",          null),
        ("list versions",       "GET",    "/versions",           null),
        ("get version",         "GET",    "/versions/1",         null),
        ("restore version",     "POST",   "/versions/1/restore", null),
        ("set stock",           "PATCH",  "/stock",              """{"stockQuantity":99}"""),
    ];

    private static readonly (string Label, string Method, string Suffix, string? Body)[] CategoryRoutes =
    [
        ("get category",    "GET",    "", null),
        ("update category", "PUT",    "", """{"name":"hijacked"}"""),
        ("delete category", "DELETE", "", null),
    ];

    public static IEnumerable<object[]> ProductCases() => ProductRoutes.Select(r => new object[] { r.Label, r.Method, r.Suffix, r.Body! });
    public static IEnumerable<object[]> CategoryCases() => CategoryRoutes.Select(r => new object[] { r.Label, r.Method, r.Suffix, r.Body! });

    private static HttpRequestMessage Request(string method, string url, string? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private static HttpRequestMessage WithHeaders(HttpRequestMessage request, string? tenant, string? market)
    {
        if (tenant != null) request.Headers.Add("X-Tenant-ID", tenant);
        if (market != null) request.Headers.Add("X-Market-ID", market);
        return request;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);
    private HttpClient SuperAdmin() => _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null); // carries no tenant

    // ════════════════════════════ products: by id ═════════════════════════════
    // 404, not 403: the answer must not confirm that someone else's id exists (as with orders and markets).

    [Theory]
    [MemberData(nameof(ProductCases))]
    public async Task Product_LoginOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string suffix, string? body)
    {
        var product = _api.AddProduct(ApiFactory.TenantA);
        var before = _api.SnapshotProduct(product.Id);

        var response = await LoginOf(ApiFactory.TenantB).SendAsync(Request(method, $"api/v1/products/{product.Id}{suffix}", body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotProduct(product.Id));
    }

    [Theory]
    [MemberData(nameof(ProductCases))]
    public async Task Product_KeyOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string suffix, string? body)
    {
        var product = _api.AddProduct(ApiFactory.TenantA);
        var before = _api.SnapshotProduct(product.Id);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).SendAsync(Request(method, $"api/v1/products/{product.Id}{suffix}", body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotProduct(product.Id));
    }

    /// <summary>A login that names no tenant and isn't a superadmin has access to nothing — fail closed.</summary>
    [Fact]
    public async Task Product_LoginWithoutATenant_Is404()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync($"api/v1/products/{product.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(ProductCases))]
    public async Task Product_LoginOfItsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        var response = await LoginOf(ApiFactory.TenantA).SendAsync(Request(method, $"api/v1/products/{product.Id}{suffix}", body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(ProductCases))]
    public async Task Product_KeyOfItsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(method, $"api/v1/products/{product.Id}{suffix}", body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Fact]
    public async Task Product_SuperAdmin_ReachesAnyTenantsProduct()
    {
        var ofA = _api.AddProduct(ApiFactory.TenantA);
        var ofB = _api.AddProduct(ApiFactory.TenantB);

        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().GetAsync($"api/v1/products/{ofA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().GetAsync($"api/v1/products/{ofB.Id}/versions")).StatusCode);
    }

    // ════════════════════════════ products: listing ═══════════════════════════
    // The list used to filter on whatever tenant the client sent, and on nothing when it sent none.

    [Fact]
    public async Task ProductList_Key_IsPinnedToItsOwnTenant_EvenWithNoHeaders()
    {
        var own = _api.AddProduct(ApiFactory.TenantA);
        var foreign = _api.AddProduct(ApiFactory.TenantB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync("api/v1/products?status=all");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await ReadRows(response);
        Assert.Contains(rows, r => r.Id == own.Id);
        Assert.DoesNotContain(rows, r => r.Id == foreign.Id);
        Assert.All(rows, r => Assert.Equal(ApiFactory.TenantA, r.TenantId));
    }

    [Fact]
    public async Task ProductList_KeyNamingAnotherTenantInTheHeader_Is403()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA, tenantHeader: ApiFactory.TenantB).GetAsync("api/v1/products?status=all");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProductList_LoginNamingAnotherTenantInTheQuery_Is403()
    {
        var response = await LoginOf(ApiFactory.TenantA).GetAsync($"api/v1/products?tenantId={ApiFactory.TenantB}&status=all");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProductList_LoginWithoutATenant_Is403()
    {
        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync("api/v1/products?status=all");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ProductList_SuperAdmin_SeesEveryTenant_OrTheOneAskedFor()
    {
        var ofA = _api.AddProduct(ApiFactory.TenantA);
        var ofB = _api.AddProduct(ApiFactory.TenantB);

        var all = await ReadRows(await SuperAdmin().GetAsync("api/v1/products?status=all"));
        var onlyB = await ReadRows(await SuperAdmin().GetAsync($"api/v1/products?status=all&tenantId={ApiFactory.TenantB}"));

        Assert.Contains(all, r => r.Id == ofA.Id);
        Assert.Contains(all, r => r.Id == ofB.Id);
        Assert.Contains(onlyB, r => r.Id == ofB.Id);
        Assert.DoesNotContain(onlyB, r => r.Id == ofA.Id);
    }

    // ════════════════════════════ products: creating ══════════════════════════
    // The tenant used to be whatever the body or header said, so one tenant could plant products in
    // another's store.

    [Fact]
    public async Task ProductCreate_ForAnotherTenantByBody_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/products",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantB}}","marketId":"{{ApiFactory.MarketB}}","name":"Planted","price":5}"""));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllProducts(), p => p.Id == id);
    }

    [Fact]
    public async Task ProductCreate_ForAnotherTenantByHeader_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(WithHeaders(
            new HttpRequestMessage(HttpMethod.Post, "api/v1/products") { Content = Json($$"""{"id":"{{id}}","name":"Planted","price":5}""") },
            ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllProducts(), p => p.Id == id);
    }

    /// <summary>Its own tenant, but a store that belongs to someone else: still planting into another tenant's store.</summary>
    [Fact]
    public async Task ProductCreate_IntoAnotherTenantsMarket_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/products",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantA}}","marketId":"{{ApiFactory.MarketB}}","name":"Planted","price":5}"""));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllProducts(), p => p.Id == id);
    }

    [Fact]
    public async Task ProductCreate_ForItsOwnTenant_Succeeds()
    {
        var id = $"f04-own-{Guid.NewGuid():N}";

        var byBody = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/products",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantA}}","marketId":"{{ApiFactory.MarketA}}","name":"Own","price":5}"""));
        var byHeader = await LoginOf(ApiFactory.TenantA).SendAsync(WithHeaders(
            new HttpRequestMessage(HttpMethod.Post, "api/v1/products") { Content = Json("""{"name":"Own too","price":5}""") },
            ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.Created, byBody.StatusCode);
        Assert.Equal(HttpStatusCode.Created, byHeader.StatusCode);
        Assert.Contains(_api.AllProducts(), p => p.Id == id && p.TenantId == ApiFactory.TenantA);
    }

    // ════════════════════════════ categories: by id ═══════════════════════════

    [Theory]
    [MemberData(nameof(CategoryCases))]
    public async Task Category_LoginOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string suffix, string? body)
    {
        var category = _api.AddCategory(ApiFactory.TenantA);
        var before = _api.SnapshotCategory(category.Id);

        var response = await LoginOf(ApiFactory.TenantB).SendAsync(Request(method, $"api/v1/categories/{category.Id}{suffix}", body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotCategory(category.Id));
    }

    [Theory]
    [MemberData(nameof(CategoryCases))]
    public async Task Category_KeyOfAnotherTenant_Is404_AndLeavesItAlone(string label, string method, string suffix, string? body)
    {
        var category = _api.AddCategory(ApiFactory.TenantA);
        var before = _api.SnapshotCategory(category.Id);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB).SendAsync(Request(method, $"api/v1/categories/{category.Id}{suffix}", body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.Equal(before, _api.SnapshotCategory(category.Id));
    }

    [Fact]
    public async Task Category_LoginWithoutATenant_Is404()
    {
        var category = _api.AddCategory(ApiFactory.TenantA);

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync($"api/v1/categories/{category.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(CategoryCases))]
    public async Task Category_LoginOfItsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var category = _api.AddCategory(ApiFactory.TenantA);

        var response = await LoginOf(ApiFactory.TenantA).SendAsync(Request(method, $"api/v1/categories/{category.Id}{suffix}", body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(CategoryCases))]
    public async Task Category_KeyOfItsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var category = _api.AddCategory(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Request(method, $"api/v1/categories/{category.Id}{suffix}", body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Fact]
    public async Task Category_SuperAdmin_ReachesAnyTenantsCategory()
    {
        var ofB = _api.AddCategory(ApiFactory.TenantB);

        Assert.Equal(HttpStatusCode.OK, (await SuperAdmin().GetAsync($"api/v1/categories/{ofB.Id}")).StatusCode);
    }

    // ════════════════════════════ categories: listing ═════════════════════════

    [Fact]
    public async Task CategoryList_Key_IsPinnedToItsOwnTenant_EvenWithNoHeaders()
    {
        var own = _api.AddCategory(ApiFactory.TenantA);
        var foreign = _api.AddCategory(ApiFactory.TenantB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync("api/v1/categories");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await ReadRows(response);
        Assert.Contains(rows, r => r.Id == own.Id);
        Assert.DoesNotContain(rows, r => r.Id == foreign.Id);
        Assert.All(rows, r => Assert.Equal(ApiFactory.TenantA, r.TenantId));
    }

    [Fact]
    public async Task CategoryList_KeyNamingAnotherTenantInTheHeader_Is403()
    {
        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA, tenantHeader: ApiFactory.TenantB).GetAsync("api/v1/categories");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CategoryList_LoginNamingAnotherTenantInTheQuery_Is403()
    {
        var response = await LoginOf(ApiFactory.TenantA).GetAsync($"api/v1/categories?tenantId={ApiFactory.TenantB}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CategoryList_LoginWithoutATenant_Is403()
    {
        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync("api/v1/categories");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CategoryList_SuperAdmin_SeesEveryTenant_OrTheOneAskedFor()
    {
        var ofA = _api.AddCategory(ApiFactory.TenantA);
        var ofB = _api.AddCategory(ApiFactory.TenantB);

        var all = await ReadRows(await SuperAdmin().GetAsync("api/v1/categories"));
        var onlyB = await ReadRows(await SuperAdmin().GetAsync($"api/v1/categories?tenantId={ApiFactory.TenantB}"));

        Assert.Contains(all, r => r.Id == ofA.Id);
        Assert.Contains(all, r => r.Id == ofB.Id);
        Assert.Contains(onlyB, r => r.Id == ofB.Id);
        Assert.DoesNotContain(onlyB, r => r.Id == ofA.Id);
    }

    // ════════════════════════════ categories: creating ════════════════════════

    [Fact]
    public async Task CategoryCreate_ForAnotherTenantByBody_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/categories",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantB}}","marketId":"{{ApiFactory.MarketB}}","name":"Planted"}"""));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllCategories(), c => c.Id == id);
    }

    [Fact]
    public async Task CategoryCreate_ForAnotherTenantByHeader_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(WithHeaders(
            new HttpRequestMessage(HttpMethod.Post, "api/v1/categories") { Content = Json($$"""{"id":"{{id}}","name":"Planted"}""") },
            ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllCategories(), c => c.Id == id);
    }

    [Fact]
    public async Task CategoryCreate_IntoAnotherTenantsMarket_Is403_AndCreatesNothing()
    {
        var id = $"f04-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/categories",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantA}}","marketId":"{{ApiFactory.MarketB}}","name":"Planted"}"""));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(_api.AllCategories(), c => c.Id == id);
    }

    [Fact]
    public async Task CategoryCreate_ForItsOwnTenant_Succeeds()
    {
        var id = $"f04-own-{Guid.NewGuid():N}";

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).PostAsync("api/v1/categories",
            Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantA}}","marketId":"{{ApiFactory.MarketA}}","name":"Own"}"""));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains(_api.AllCategories(), c => c.Id == id && c.TenantId == ApiFactory.TenantA);
    }

    private record Row(string Id, string TenantId);

    private static async Task<List<Row>> ReadRows(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.EnumerateArray()
            .Select(e => new Row(e.GetProperty("id").GetString()!, e.GetProperty("tenantId").GetString()!))
            .ToList();
    }
}
