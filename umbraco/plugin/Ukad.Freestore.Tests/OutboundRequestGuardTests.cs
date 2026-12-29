using System.Net;
using System.Net.Sockets;
using Ukad.Freestore.AzureBlob;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F14: the connection tests take an address from the request body and make the Umbraco server call
/// it. They must refuse what has no legitimate use (metadata/link-local, other schemes, credentials),
/// must not follow a redirect to such an address, and must not echo what the server saw.
/// </summary>
public class OutboundRequestGuardTests
{
    // ── which addresses ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://api.example.com/api/v1")]
    [InlineData("http://localhost:5180/api/v1")]       // the documented default
    [InlineData("http://127.0.0.1:5180/api/v1")]
    [InlineData("http://freestore-api:8080/api/v1")]       // a service name in a cluster
    [InlineData("http://10.0.4.7:8080/api/v1")]        // private ranges are where the API normally lives
    [InlineData("http://[::1]:5180/api/v1")]
    public void Ordinary_addresses_are_allowed(string url) => Assert.Null(OutboundRequestGuard.ValidateUrl(url));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("api.example.com/api/v1")]             // not absolute
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://api.example.com/")]
    [InlineData("gopher://api.example.com/")]
    [InlineData("https://user:secret@api.example.com/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://169.254.170.2/v2/credentials")]
    [InlineData("http://[fd00:ec2::254]/latest/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]  // the same address in IPv6 clothing
    [InlineData("http://0.0.0.0:80/")]
    public void Addresses_with_no_legitimate_use_are_refused(string url)
        => Assert.NotNull(OutboundRequestGuard.ValidateUrl(url));

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("169.254.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", false)]
    public void IsBlocked_classifies_addresses(string address, bool blocked)
        => Assert.Equal(blocked, OutboundRequestGuard.IsBlocked(IPAddress.Parse(address)));

    // ── where the socket opens ───────────────────────────────────────────────

    /// <summary>The URL check cannot see a host name that resolves to a blocked address, so the handler checks
    /// again after DNS. A literal IP exercises the same path without a network.</summary>
    [Fact]
    public async Task The_handler_refuses_to_connect_to_a_blocked_address()
    {
        using var client = new HttpClient(OutboundRequestGuard.CreateHandler());

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("http://169.254.169.254/latest/meta-data/"));
    }

    /// <summary>A public-looking URL that redirects to the metadata service must not take the request there.</summary>
    [Fact]
    public async Task The_handler_does_not_follow_a_redirect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            await stream.ReadAsync(new byte[4096]);
            var reply = "HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest/meta-data/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
            await stream.WriteAsync(reply);
        });

        try
        {
            using var client = new HttpClient(OutboundRequestGuard.CreateHandler());
            var response = await client.GetAsync($"http://127.0.0.1:{port}/");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);   // answered as is, not followed
        }
        finally
        {
            listener.Stop();
            await server;
        }
    }

    // ── Test connection ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@api.example.com/")]
    public async Task Test_connection_refuses_the_address_without_calling_it(string url)
    {
        var handler = new CapturingHandler();
        var service = new CommerceSettingsService(new FakeKeyValueService(), new FakeHttpClientFactory(handler), NullLogger<CommerceSettingsService>.Instance);

        var result = await service.TestConnectionAsync(new CommerceSettings { ApiBaseUrl = url, TenantId = "tenant-a", ApiKey = "sk_live_typed" });

        Assert.False(result.Success);
        Assert.Empty(handler.Requests);
    }

    /// <summary>What the connection attempt hit (a refused port, a host that does not resolve) says what is
    /// listening where; it goes to the log, not to the caller.</summary>
    [Fact]
    public async Task Test_connection_does_not_echo_the_exception_text()
    {
        var service = new CommerceSettingsService(
            new FakeKeyValueService(),
            new FakeHttpClientFactory(new ThrowingHandler(new HttpRequestException("No connection could be made because the target machine actively refused it. (10.0.4.7:6379)"))),
            NullLogger<CommerceSettingsService>.Instance);

        var result = await service.TestConnectionAsync(new CommerceSettings { ApiBaseUrl = "http://10.0.4.7:6379", TenantId = "tenant-a" });

        Assert.False(result.Success);
        Assert.DoesNotContain("10.0.4.7", result.Message);
        Assert.DoesNotContain("refused", result.Message);
    }

    [Fact]
    public async Task Test_connection_does_not_echo_an_unexpected_exception_either()
    {
        var service = new CommerceSettingsService(
            new FakeKeyValueService(),
            new FakeHttpClientFactory(new ThrowingHandler(new InvalidOperationException("secret internal detail"))),
            NullLogger<CommerceSettingsService>.Instance);

        var result = await service.TestConnectionAsync(new CommerceSettings { ApiBaseUrl = "https://api.example.com/api/v1", TenantId = "tenant-a" });

        Assert.False(result.Success);
        Assert.DoesNotContain("secret internal detail", result.Message);
    }

    // ── Save ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Saving_an_address_the_test_would_refuse_is_a_400()
    {
        var keyValues = new FakeKeyValueService();
        var service = new CommerceSettingsService(keyValues, new FakeHttpClientFactory(new CapturingHandler()), NullLogger<CommerceSettingsService>.Instance);

        var result = await new CommerceSettingsApiController(service).SaveSettings(
            new CommerceSettings { ApiBaseUrl = "http://169.254.169.254/", TenantId = "tenant-a" });

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(keyValues.Store);
    }

    // ── Photo provider ───────────────────────────────────────────────────────

    /// <summary>The connection string picks the endpoint (BlobEndpoint, EndpointSuffix), so it can aim the
    /// storage SDK anywhere; the provider checks where it points before sending anything.</summary>
    [Theory]
    [InlineData("DefaultEndpointsProtocol=http;AccountName=a;AccountKey=a2V5;BlobEndpoint=http://169.254.169.254/blobs;")]
    [InlineData("BlobEndpoint=http://169.254.169.254:80/;SharedAccessSignature=sv=2020&sig=x")]
    public async Task Photo_test_refuses_a_connection_string_aimed_at_a_blocked_address(string connectionString)
    {
        var result = await new AzureBlobPhotoProvider().TestConnectionAsync(
            new PhotoProviderSettings { ProviderKey = "azure-blob", ConnectionString = connectionString, ContainerName = "photos" });

        Assert.False(result.Success);
        Assert.Contains("not allowed", result.Message);
    }

    [Fact]
    public async Task Photo_test_does_not_echo_the_connection_string()
    {
        const string secret = "AccountKey=c3VwZXItc2VjcmV0LWtleQ==";
        var result = await new AzureBlobPhotoProvider().TestConnectionAsync(
            new PhotoProviderSettings { ProviderKey = "azure-blob", ConnectionString = $"BlobEndpoint=http://169.254.169.254/;AccountName=a;{secret}", ContainerName = "photos" });

        Assert.DoesNotContain("c3VwZXI", result.Message);
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw exception;
    }
}
