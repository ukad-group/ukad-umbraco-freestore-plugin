using System.Net;
using System.Net.Http.Json;
using Freestore.Api.Services;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// GET /api/v1/orders/stats, behind the Umbraco plugin's Analytics view. The view used to fetch the first 500 orders
/// and add them up in the browser, counting revenue from paid and shipped orders: these pin that the figures cover
/// every order of the store, that only completed orders are revenue, that processing is pending, and that the
/// endpoint is scoped like the order list. Each test uses a store of its own, since the fixture's database is shared.
/// </summary>
[Collection("DataStore")]
public class OrderStatsTests : IClassFixture<ApiFactory>
{
    private const string Url = "api/v1/orders/stats";
    private readonly ApiFactory _api;

    public OrderStatsTests(ApiFactory api) => _api = api;

    [Fact]
    public async Task CountsEveryOrderOfTheStore_NotOnePage()
    {
        var market = NewMarket();
        AddOrders(market, "completed", count: 450, total: 10m);
        AddOrders(market, "processing", count: 100, total: 99m);
        AddOrders(market, "paid", count: 40, total: 1000m);
        AddOrders(market, "shipped", count: 10, total: 1000m);

        var stats = await GetStats(_api.ClientWithKey(ApiFactory.KeyTenantA), market);

        Assert.Equal(600, stats.TotalCount);
        Assert.Equal(450, stats.CompletedCount);
        Assert.Equal(4500m, stats.Revenue);
        Assert.Equal(10m, stats.AverageOrderValue);
        Assert.Equal(100, stats.PendingCount);
    }

    [Fact]
    public async Task RevenueIsCompletedOrdersOnly_ProcessingIsPending()
    {
        var market = NewMarket();
        AddOrders(market, "completed", count: 2, total: 50m);
        AddOrders(market, "Completed", count: 1, total: 20m);   // a status written in another case is the same status
        AddOrders(market, "paid", count: 3, total: 500m);
        AddOrders(market, "shipped", count: 1, total: 500m);
        AddOrders(market, "pending", count: 2, total: 5m);
        AddOrders(market, "processing", count: 4, total: 5m);
        AddOrders(market, "new", count: 1, total: 5m);
        AddOrders(market, "cancelled", count: 1, total: 700m);
        AddOrders(market, "refunded", count: 1, total: 700m);

        var stats = await GetStats(_api.ClientWithKey(ApiFactory.KeyTenantA), market);

        Assert.Equal(16, stats.TotalCount);
        Assert.Equal(120m, stats.Revenue);
        Assert.Equal(3, stats.CompletedCount);
        Assert.Equal(40m, stats.AverageOrderValue);
        Assert.Equal(7, stats.PendingCount);

        var byStatus = stats.ByStatus.ToDictionary(s => s.Status.ToLowerInvariant());
        Assert.Equal(3, byStatus["completed"].Count);
        Assert.Equal(120m, byStatus["completed"].Revenue);
        Assert.All(stats.ByStatus.Where(s => !s.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)),
            s => Assert.Equal(0m, s.Revenue));
        Assert.Equal(4, stats.ByStatus[0].Count);   // most used first: processing
        Assert.Equal("processing", stats.ByStatus[0].Status);
    }

    [Fact]
    public async Task NoOrders_IsAllZeros()
    {
        var stats = await GetStats(_api.ClientWithKey(ApiFactory.KeyTenantA), NewMarket());

        Assert.Equal(0, stats.TotalCount);
        Assert.Equal(0m, stats.Revenue);
        Assert.Equal(0m, stats.AverageOrderValue);
        Assert.Empty(stats.ByStatus);
    }

    [Fact]
    public async Task Anonymous_Is401()
    {
        var response = await _api.CreateClient().GetAsync(Url);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Another tenant's key naming this store sees nothing of it: the tenant comes from the key.</summary>
    [Fact]
    public async Task KeyOfAnotherTenant_SeesNoneOfTheStoresOrders()
    {
        var market = NewMarket();
        AddOrders(market, "completed", count: 3, total: 10m);

        var stats = await GetStats(_api.ClientWithKey(ApiFactory.KeyTenantB), market);

        Assert.Equal(0, stats.TotalCount);
        Assert.Equal(0m, stats.Revenue);
    }

    [Fact]
    public async Task TenantHeaderOfAnotherTenant_Is403()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Add("X-Market-ID", NewMarket());

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA, tenantHeader: ApiFactory.TenantB).SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static string NewMarket() => $"stats-{Guid.NewGuid():N}";

    private static async Task<OrderStatsResponse> GetStats(HttpClient client, string market)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Add("X-Market-ID", market);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OrderStatsResponse>())!;
    }

    private void AddOrders(string market, string status, int count, decimal total)
    {
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        for (var i = 0; i < count; i++)
        {
            var id = $"stats-{Guid.NewGuid():N}";
            db.Orders.Add(new Order
            {
                Id = id,
                TenantId = ApiFactory.TenantA,
                MarketId = market,
                OrderNumber = $"ORD-{id[^8..]}",
                Status = status,
                Total = total,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }
        db.SaveChanges();
    }
}
