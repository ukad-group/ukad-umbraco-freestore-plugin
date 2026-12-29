using System.Net;
using System.Text.Json;
using Freestore.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Freestore.Api.Tests;

/// <summary>
/// Behind a proxy that terminates TLS the API is called over plain HTTP, and only <c>X-Forwarded-Proto</c> says
/// that the client used https. The header used to be ignored from every proxy but loopback, so the URL of an
/// uploaded image was stored as <c>http://</c> and an https page could not show it. It is believed from the
/// same proxies as <c>X-Forwarded-For</c> (the <c>ClientIp</c> settings), and from no one else.
/// </summary>
[Collection("DataStore")]
public class ForwardedProtoTests : IClassFixture<RateLimitedApiFactory>
{
    private readonly RateLimitedApiFactory _api;

    public ForwardedProtoTests(RateLimitedApiFactory api) => _api = api;

    [Fact]
    public async Task HttpsAtAProxyInAPrivateNetwork_IsTheSchemeOfAnUploadedImage()
        => Assert.Equal("https", await UploadedImageScheme(_api, peer: "10.0.0.5", forwardedProto: "https"));

    [Fact]
    public async Task FromTheOpenInternet_TheHeaderIsIgnored()
        => Assert.Equal("http", await UploadedImageScheme(_api, RateLimitTestClients.NewPeer(), forwardedProto: "https"));

    [Fact]
    public async Task WithoutTheHeader_TheSchemeIsTheConnections()
        => Assert.Equal("http", await UploadedImageScheme(_api, peer: "10.0.0.5", forwardedProto: null));

    /// <summary>Uploads an image as the given peer and returns the scheme of the URL the API answers with.</summary>
    internal static async Task<string> UploadedImageScheme(ApiFactory api, string peer, string? forwardedProto)
    {
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("image/png");
        var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/files/upload")
        {
            Content = new MultipartFormDataContent { { file, "files", "x.png" } }
        };
        request.Headers.Add("X-User-ID", "tester");
        request.Headers.Add("X-Tenant-ID", ApiFactory.TenantA);
        request.Headers.Add("X-Market-ID", "market-1");
        if (forwardedProto != null) request.Headers.Add("X-Forwarded-Proto", forwardedProto);

        var client = api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA).From(peer, "203.0.113.10");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var url = new Uri(Assert.Single(body.RootElement.GetProperty("urls").EnumerateArray()).GetString()!);

        var contentRoot = api.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        File.Delete(Path.Combine(contentRoot, "uploads", ApiFactory.TenantA, "market-1", Path.GetFileName(url.LocalPath)));

        return url.Scheme;
    }
}

/// <summary>A proxy on a public address is believed once the settings name it, and private networks then are not.</summary>
[Collection("DataStore")]
public class ForwardedProtoConfiguredProxyTests : IClassFixture<ConfiguredProxyApiFactory>
{
    private readonly ConfiguredProxyApiFactory _api;

    public ForwardedProtoConfiguredProxyTests(ConfiguredProxyApiFactory api) => _api = api;

    [Fact]
    public async Task OnlyTheNamedProxy_SetsTheScheme()
    {
        Assert.Equal("https", await ForwardedProtoTests.UploadedImageScheme(_api, ConfiguredProxyApiFactory.ProxyAddress, "https"));
        Assert.Equal("http", await ForwardedProtoTests.UploadedImageScheme(_api, "10.0.0.5", "https"));
    }
}
