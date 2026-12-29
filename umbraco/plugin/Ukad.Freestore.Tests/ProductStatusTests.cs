using System.Net;
using System.Text;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F07: a public page must not show a draft, inactive or deleted product, and the by-id read used to hand back
/// whatever the API had. The default read now asks for active products only and checks the status itself (an API older
/// than the fix ignores the filter); the backoffice workspace, which edits drafts, asks for every status, and the two
/// reads never share a cache entry.
/// </summary>
public class ProductStatusTests
{
    private sealed class FakeSettings : ICommerceSettingsService
    {
        public Task<CommerceSettings?> GetSettingsAsync()
            => Task.FromResult<CommerceSettings?>(new CommerceSettings { ApiBaseUrl = "https://api.example.com/api/v1", TenantId = "tenant-a", ApiKey = "k" });

        public Task<CommerceSettingsDto> GetPublicSettingsAsync() => throw new NotSupportedException();
        public Task SaveSettingsAsync(CommerceSettings settings) => throw new NotSupportedException();
        public Task<ConnectionTestResult> TestConnectionAsync(CommerceSettings settings) => throw new NotSupportedException();
    }

    /// <summary>Answers every product read with one product in the given status, whatever was asked.</summary>
    private sealed class ProductHandler(string status) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"p1","name":"P","status":"{{status}}"}""", Encoding.UTF8, "application/json")
            });
        }
    }

    private static (CommerceApiClient Client, ProductHandler Handler) NewClient(string status)
    {
        var handler = new ProductHandler(status);
        // The event aggregator is only used when a product is updated, which these tests never do.
        var client = new CommerceApiClient(new FakeHttpClientFactory(handler), new FakeSettings(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<CommerceApiClient>.Instance, null!);
        return (client, handler);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("inactive")]
    [InlineData("deleted")]
    public async Task Default_read_hides_a_product_that_is_not_active_even_if_the_api_returned_it(string status)
    {
        var (client, _) = NewClient(status);

        Assert.Null(await client.GetProductAsync("p1"));
    }

    [Fact]
    public async Task Default_read_returns_an_active_product()
    {
        var (client, handler) = NewClient("active");

        var product = await client.GetProductAsync("p1");

        Assert.NotNull(product);
        Assert.True(product!.IsActive);
        Assert.DoesNotContain("status", handler.Requests.Single().Query); // the API's default (active, for a key) is what is wanted
    }

    [Fact]
    public async Task Backoffice_read_asks_for_every_status_and_gets_the_draft()
    {
        var (client, handler) = NewClient("draft");

        var product = await client.GetProductAsync("p1", includeAllStatuses: true);

        Assert.NotNull(product);
        Assert.Equal("draft", product!.Status);
        Assert.Equal("?status=all", handler.Requests.Single().Query);
    }

    [Fact]
    public async Task A_draft_read_for_the_backoffice_is_never_served_to_a_public_page_from_the_cache()
    {
        var (client, handler) = NewClient("draft");

        Assert.NotNull(await client.GetProductAsync("p1", includeAllStatuses: true)); // cached under its own key
        Assert.Null(await client.GetProductAsync("p1"));                              // the public read must not see it

        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("active", true)]
    [InlineData("ACTIVE", true)]
    [InlineData("draft", false)]
    [InlineData("inactive", false)]
    [InlineData("deleted", false)]
    [InlineData("", false)]
    public void IsActive_is_true_only_for_active(string status, bool expected)
        => Assert.Equal(expected, new Product { Status = status }.IsActive);
}
