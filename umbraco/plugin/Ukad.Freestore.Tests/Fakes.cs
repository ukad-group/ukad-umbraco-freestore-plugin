using System.Net;
using System.Text;
using Umbraco.Cms.Core.Services;

namespace Ukad.Freestore.Tests;

/// <summary>In-memory stand-in for Umbraco's <c>umbracoKeyValue</c> table, so a test can read what really got stored.</summary>
internal sealed class FakeKeyValueService : IKeyValueService
{
    public Dictionary<string, string?> Store { get; } = new();

    public string? GetValue(string key) => Store.GetValueOrDefault(key);

    public IReadOnlyDictionary<string, string?>? FindByKeyPrefix(string keyPrefix)
        => Store.Where(x => x.Key.StartsWith(keyPrefix, StringComparison.Ordinal)).ToDictionary(x => x.Key, x => x.Value);

    public void SetValue(string key, string value) => Store[key] = value;

    public void SetValue(string key, string originValue, string newValue)
    {
        if (!TrySetValue(key, originValue, newValue))
        {
            throw new InvalidOperationException($"Key '{key}' changed concurrently");
        }
    }

    public bool TrySetValue(string key, string originValue, string newValue)
    {
        if (GetValue(key) != originValue)
        {
            return false;
        }
        Store[key] = newValue;
        return true;
    }
}

/// <summary>Answers every request with a valid tenant payload and remembers what was sent.</summary>
internal sealed class CapturingHandler : HttpMessageHandler
{
    public List<(Uri Url, string? ApiKey)> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var apiKey = request.Headers.TryGetValues("X-API-Key", out var values) ? values.Single() : null;
        Requests.Add((request.RequestUri!, apiKey));

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tenantId":"tenant-a","tenantName":"Tenant A","markets":[]}""", Encoding.UTF8, "application/json")
        });
    }
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}
