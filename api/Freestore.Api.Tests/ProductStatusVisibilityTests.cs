using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F07: <c>GET products/{id}</c> (and by-slug) answered a product in any status, so a storefront holding an API key could
/// render a draft, inactive or deleted product by typing its id. The list already defaulted to active products; the
/// single reads now do too, for a key. A backoffice login still sees every status (the admin edits drafts), and
/// <c>status</c> speaks the list's language so a caller that needs a draft (the Umbraco backoffice, which also holds a key)
/// can ask for it. A product that is not shown is answered like a missing one.
/// </summary>
[Collection("DataStore")]
public class ProductStatusVisibilityTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public ProductStatusVisibilityTests(ApiFactory api) => _api = api;

    private HttpClient Login() => _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA);
    private HttpClient Key() => _api.ClientWithKey(ApiFactory.KeyTenantA);

    private async Task<(string Id, string Slug)> Create(string status)
    {
        var name = $"F07 {status} {Guid.NewGuid():N}"[..24];
        var response = await Login().PostAsync("/api/v1/products", new StringContent(
            $$"""{"tenantId":"tenant-a","marketId":"market-1","name":"{{name}}","price":10,"status":"{{status}}"}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (body.GetProperty("id").GetString()!, body.GetProperty("slug").GetString()!);
    }

    private static string ById(string id, string? status = null) => $"/api/v1/products/{id}" + (status == null ? "" : $"?status={status}");

    private static string BySlug(string slug, string? status = null)
        => $"/api/v1/products/by-slug/{slug}?marketId=market-1" + (status == null ? "" : $"&status={status}");

    [Fact]
    public async Task Key_SeesAnActiveProduct_ByIdAndBySlug()
    {
        var (id, slug) = await Create("active");

        Assert.Equal(HttpStatusCode.OK, (await Key().GetAsync(ById(id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Key().GetAsync(BySlug(slug))).StatusCode);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("inactive")]
    public async Task Key_DoesNotSeeAProductThatIsNotActive_ByDefault(string status)
    {
        var (id, slug) = await Create(status);

        Assert.Equal(HttpStatusCode.NotFound, (await Key().GetAsync(ById(id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Key().GetAsync(BySlug(slug))).StatusCode);
    }

    [Fact]
    public async Task Key_DoesNotSeeADeletedProduct_ByDefault()
    {
        var (id, _) = await Create("active");
        await Login().DeleteAsync($"/api/v1/products/{id}");

        Assert.Equal(HttpStatusCode.NotFound, (await Key().GetAsync(ById(id))).StatusCode);
    }

    [Fact]
    public async Task Key_CanAskForAnotherStatus_WithTheListsWords()
    {
        var (id, slug) = await Create("draft");

        Assert.Equal(HttpStatusCode.OK, (await Key().GetAsync(ById(id, "all"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Key().GetAsync(ById(id, "DRAFT"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Key().GetAsync(BySlug(slug, "all"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Key().GetAsync(ById(id, "active"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Key().GetAsync(BySlug(slug, "inactive"))).StatusCode);
    }

    [Fact]
    public async Task Login_SeesEveryStatus_AsBefore_AndMayStillNarrowIt()
    {
        var (id, slug) = await Create("draft");

        Assert.Equal(HttpStatusCode.OK, (await Login().GetAsync(ById(id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login().GetAsync(BySlug(slug))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Login().GetAsync(ById(id, "active"))).StatusCode);
    }

    [Fact]
    public async Task AHiddenProduct_IsAnsweredLikeAMissingOne()
    {
        var (id, _) = await Create("draft");

        var hidden = await Key().GetAsync(ById(id));
        var missing = await Key().GetAsync(ById("no-such-product"));

        Assert.Equal(missing.StatusCode, hidden.StatusCode);
        Assert.Equal(Strip(await missing.Content.ReadAsStringAsync()), Strip(await hidden.Content.ReadAsStringAsync()));
    }

    private static string Strip(string body)
        => System.Text.RegularExpressions.Regex.Replace(body, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"\"");
}
