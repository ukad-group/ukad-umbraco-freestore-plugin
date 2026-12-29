using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F07, the other half: the cart and checkout are anonymous (a shopper needs no account), so nothing about who is
/// calling can keep a draft, inactive or deleted product out of a cart. What can is the product itself: only an
/// <b>active</b> one is sold. Adding or re-quantifying a line refuses the rest like a missing product, and checkout
/// refuses a cart holding a product that was taken off sale after it was added (the line is a snapshot that would
/// otherwise still check out). Driven anonymously over HTTP, as a storefront does.
/// </summary>
[Collection("DataStore")]
public class SellableProductTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public SellableProductTests(ApiFactory api) => _api = api;

    private HttpClient Login() => _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA);

    private HttpClient Shopper(string session)
    {
        var client = _api.CreateClient(); // no credentials at all
        client.DefaultRequestHeaders.Add("X-Session-ID", session);
        client.DefaultRequestHeaders.Add("X-Tenant-ID", ApiFactory.TenantA);
        client.DefaultRequestHeaders.Add("X-Market-ID", ApiFactory.MarketA);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private async Task<(string Id, string Name)> CreateProduct(string status)
    {
        var name = $"F07 cart {status} {Guid.NewGuid():N}"[..28];
        var response = await Login().PostAsync("/api/v1/products", Json(
            $$"""{"tenantId":"tenant-a","marketId":"market-1","name":"{{name}}","price":10,"stockQuantity":50,"status":"{{status}}"}"""));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (body.GetProperty("id").GetString()!, name);
    }

    private async Task SetStatus(string id, string name, string status)
    {
        var response = await Login().PutAsync($"/api/v1/products/{id}", Json(
            $$"""{"name":"{{name}}","price":10,"stockQuantity":50,"status":"{{status}}"}"""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static StringContent Add(string productId) => Json($$"""{"productId":"{{productId}}","quantity":1}""");

    private static string NewSession() => $"session-{Guid.NewGuid():N}";

    private const string Order = """{"sessionId":"{0}","customer":{"fullName":"Test User","email":"test@example.com"},"shippingAddress":{"street":"Main 1","city":"City","postalCode":"00000","country":"SE"}}""";

    private static StringContent OrderFor(string session) => Json(Order.Replace("{0}", session));

    // ═════════════════════════════════ cart ═════════════════════════════════

    [Fact]
    public async Task AnActiveProduct_CanBeAddedByAnAnonymousShopper()
    {
        var (id, _) = await CreateProduct("active");

        var response = await Shopper(NewSession()).PostAsync("/api/v1/cart/items", Add(id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("inactive")]
    public async Task AProductThatIsNotActive_CannotBeAddedToACart(string status)
    {
        var (id, _) = await CreateProduct(status);
        var session = NewSession();

        var response = await Shopper(session).PostAsync("/api/v1/cart/items", Add(id));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(JsonDocument.Parse(await Shopper(session).GetStringAsync("/api/v1/cart")).RootElement.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ADeletedProduct_CannotBeAddedToACart()
    {
        var (id, _) = await CreateProduct("active");
        await Login().DeleteAsync($"/api/v1/products/{id}");

        Assert.Equal(HttpStatusCode.NotFound, (await Shopper(NewSession()).PostAsync("/api/v1/cart/items", Add(id))).StatusCode);
    }

    [Fact]
    public async Task ARefusedProduct_IsAnsweredLikeAMissingOne()
    {
        var (id, _) = await CreateProduct("draft");

        var hidden = await Shopper(NewSession()).PostAsync("/api/v1/cart/items", Add(id));
        var missing = await Shopper(NewSession()).PostAsync("/api/v1/cart/items", Add("no-such-product"));

        Assert.Equal(missing.StatusCode, hidden.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await hidden.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ALineWhoseProductWasTakenOffSale_CannotHaveItsQuantityChanged()
    {
        var (id, name) = await CreateProduct("active");
        var shopper = Shopper(NewSession());
        var line = JsonDocument.Parse(await (await shopper.PostAsync("/api/v1/cart/items", Add(id))).Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetString();
        await SetStatus(id, name, "draft");

        var response = await shopper.PutAsync($"/api/v1/cart/items/{line}", Json("""{"quantity":2}"""));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ═══════════════════════════════ checkout ═══════════════════════════════

    [Fact]
    public async Task Checkout_OrdersACartOfActiveProducts()
    {
        var (id, _) = await CreateProduct("active");
        var session = NewSession();
        await Shopper(session).PostAsync("/api/v1/cart/items", Add(id));

        var response = await Shopper(session).PostAsync("/api/v1/orders", OrderFor(session));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("inactive")]
    [InlineData("deleted")]
    public async Task Checkout_RefusesACartWhoseProductWasTakenOffSaleAfterItWasAdded(string status)
    {
        var (id, name) = await CreateProduct("active");
        var session = NewSession();
        await Shopper(session).PostAsync("/api/v1/cart/items", Add(id));
        if (status == "deleted") await Login().DeleteAsync($"/api/v1/products/{id}");
        else await SetStatus(id, name, status);

        var response = await Shopper(session).PostAsync("/api/v1/orders", OrderFor(session));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(name, await response.Content.ReadAsStringAsync()); // tells the shopper which line to remove
    }

    [Fact]
    public async Task ResubmittingCheckout_AlsoRefusesAProductTakenOffSaleMeanwhile()
    {
        var (id, name) = await CreateProduct("active");
        var session = NewSession();
        await Shopper(session).PostAsync("/api/v1/cart/items", Add(id));
        var created = JsonDocument.Parse(await (await Shopper(session).PostAsync("/api/v1/orders", OrderFor(session)))
            .Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        await SetStatus(id, name, "draft");

        var response = await Login().PutAsync($"/api/v1/orders/{created}", OrderFor(session));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
