using System.Net;
using System.Text;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ukad.Freestore.Tests;

/// <summary>
/// The Analytics view's figures come from the API's GET /orders/stats, worked out over every order of the store (it
/// used to add up the first 500 orders in the browser). The client asks for the right store and reads the API's
/// figures as they are; an API without the endpoint gives null, which the backoffice endpoint turns into an error.
/// </summary>
public class OrderStatsTests
{
    private const string StatsJson = """
        {"totalCount":612,"revenue":4500.50,"completedCount":450,"averageOrderValue":10.00,"pendingCount":100,
         "byStatus":[{"status":"completed","count":450,"revenue":4500.50},{"status":"processing","count":100,"revenue":0}]}
        """;

    private sealed class FakeSettings : ICommerceSettingsService
    {
        public Task<CommerceSettings?> GetSettingsAsync()
            => Task.FromResult<CommerceSettings?>(new CommerceSettings
            {
                ApiBaseUrl = "https://api.example.com/api/v1", TenantId = "tenant-a", MarketId = "market-1", ApiKey = "k"
            });

        public Task<CommerceSettingsDto> GetPublicSettingsAsync() => throw new NotSupportedException();
        public Task SaveSettingsAsync(CommerceSettings settings) => throw new NotSupportedException();
        public Task<ConnectionTestResult> TestConnectionAsync(CommerceSettings settings) => throw new NotSupportedException();
    }

    private sealed class StatsHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private static (CommerceApiClient Client, StatsHandler Handler) NewClient(HttpStatusCode status, string body)
    {
        var handler = new StatsHandler(status, body);
        var client = new CommerceApiClient(new FakeHttpClientFactory(handler), new FakeSettings(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<CommerceApiClient>.Instance, null!);
        return (client, handler);
    }

    [Fact]
    public async Task Reads_the_apis_figures_for_the_chosen_store()
    {
        var (client, handler) = NewClient(HttpStatusCode.OK, StatsJson);

        var stats = await client.GetOrderStatsAsync("market-2");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.com/api/v1/orders/stats", request.RequestUri!.ToString());
        Assert.Equal("tenant-a", request.Headers.GetValues("X-Tenant-ID").Single());
        Assert.Equal("market-2", request.Headers.GetValues("X-Market-ID").Single());

        Assert.NotNull(stats);
        Assert.Equal(612, stats!.TotalCount);
        Assert.Equal(4500.50m, stats.Revenue);
        Assert.Equal(450, stats.CompletedCount);
        Assert.Equal(10.00m, stats.AverageOrderValue);
        Assert.Equal(100, stats.PendingCount);
        Assert.Equal(["completed", "processing"], stats.ByStatus.Select(s => s.Status));
    }

    [Fact]
    public async Task Without_a_store_asks_for_the_configured_one()
    {
        var (client, handler) = NewClient(HttpStatusCode.OK, StatsJson);

        await client.GetOrderStatsAsync();

        Assert.Equal("market-1", Assert.Single(handler.Requests).Headers.GetValues("X-Market-ID").Single());
    }

    /// <summary>An API from before the endpoint answers 404: that is an error to show, not a store with no orders.</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task An_api_that_cannot_answer_gives_null_not_zeros(HttpStatusCode status)
    {
        var (client, _) = NewClient(status, "{}");

        Assert.Null(await client.GetOrderStatsAsync());
    }
}
