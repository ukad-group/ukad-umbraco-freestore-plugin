using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Freestore.Api.RateLimiting;
using Freestore.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Freestore.Api.Tests;

/// <summary>
/// The API with rate limiting switched on and small limits, so a handful of requests reaches them.
/// <para>
/// The test host has no network peer, so the address a request comes "from" is taken from the
/// <c>X-Test-Peer</c> header (set on the connection before the pipeline sees the request). That lets a test
/// be a client on the open internet, or a reverse proxy in a private network that forwards for a client.
/// </para>
/// </summary>
public class RateLimitedApiFactory : ApiFactory
{
    public const string PeerHeader = "X-Test-Peer";

    // Small enough to reach, different enough to tell apart which rule refused a request.
    public const int Login = 3, Webhook = 3, Storefront = 3, Images = 3, Anonymous = 12, Authenticated = 4;

    protected virtual IEnumerable<KeyValuePair<string, string>> ExtraSettings => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("RateLimiting:Enabled", "true");
        builder.UseSetting("RateLimiting:Login:PermitLimit", Login.ToString());
        builder.UseSetting("RateLimiting:Webhook:PermitLimit", Webhook.ToString());
        builder.UseSetting("RateLimiting:Storefront:PermitLimit", Storefront.ToString());
        builder.UseSetting("RateLimiting:Images:PermitLimit", Images.ToString());
        builder.UseSetting("RateLimiting:Anonymous:PermitLimit", Anonymous.ToString());
        builder.UseSetting("RateLimiting:Authenticated:PermitLimit", Authenticated.ToString());
        foreach (var (key, value) in ExtraSettings) builder.UseSetting(key, value);

        builder.ConfigureServices(services => services.AddTransient<IStartupFilter, PeerAddressStartupFilter>());
    }

    private sealed class PeerAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var peer) && IPAddress.TryParse(peer, out var address))
                    context.Connection.RemoteIpAddress = address;
                return continuation();
            });
            next(app);
        };
    }
}

/// <summary>Trusts <c>X-Forwarded-For</c> only from one named public proxy, not from private networks.</summary>
public sealed class ConfiguredProxyApiFactory : RateLimitedApiFactory
{
    public const string ProxyAddress = "198.19.0.7";

    protected override IEnumerable<KeyValuePair<string, string>> ExtraSettings =>
    [
        new("ClientIp:TrustPrivateNetworks", "false"),
        new("ClientIp:KnownProxies:0", ProxyAddress)
    ];
}

internal static class RateLimitTestClients
{
    private static int _next;

    /// <summary>An address of its own (from the benchmarking range, which is neither private nor in use), so tests
    /// that share a host never count against one another's buckets.</summary>
    public static string NewPeer()
    {
        var n = Interlocked.Increment(ref _next);
        return $"198.18.{n / 250}.{n % 250 + 1}";
    }

    public static HttpClient From(this HttpClient client, string peer, string? forwardedFor = null)
    {
        client.DefaultRequestHeaders.Add(RateLimitedApiFactory.PeerHeader, peer);
        if (forwardedFor != null) client.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return client;
    }

    /// <summary>A login that fails fast (unknown email: no bcrypt), which is all the limiter cares about.</summary>
    public static Task<HttpResponseMessage> TryLogin(this HttpClient client)
        => client.PostAsJsonAsync("api/v1/auth/login", new { email = "nobody@example.com", password = "wrong" });

    /// <summary>The status of each of <paramref name="count"/> logins in a row.</summary>
    public static async Task<List<HttpStatusCode>> TryLogins(this HttpClient client, int count)
    {
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++) statuses.Add((await client.TryLogin()).StatusCode);
        return statuses;
    }
}

/// <summary>F11: the limits each public entry point has, and that they hold per caller.</summary>
[Collection("DataStore")]
public class RateLimitingTests : IClassFixture<RateLimitedApiFactory>
{
    private readonly RateLimitedApiFactory _api;

    public RateLimitingTests(RateLimitedApiFactory api) => _api = api;

    private HttpClient Client(string peer, string? forwardedFor = null) => _api.CreateClient().From(peer, forwardedFor);

    // ── login ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Login_IsRefusedOnceTheLimitIsUsed_WithRetryAfterAndTheErrorBody()
    {
        var client = Client(RateLimitTestClients.NewPeer());

        var statuses = await client.TryLogins(RateLimitedApiFactory.Login);
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));

        var refused = await client.TryLogin();

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("application/json", refused.Content.Headers.ContentType?.MediaType);

        Assert.True(refused.Headers.TryGetValues("Retry-After", out var retryAfter));
        var seconds = int.Parse(Assert.Single(retryAfter!));
        Assert.InRange(seconds, 1, 60);

        using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        Assert.Equal("Too many requests. Try again later.", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Login_TheLimitCoversAnAttemptThatWouldHaveSucceeded()
    {
        var client = Client(RateLimitTestClients.NewPeer());
        await client.TryLogins(RateLimitedApiFactory.Login);

        // Right credentials (the seeded demo superadmin), but this address has used up its attempts: a
        // guess that happens to be right must not get through where the wrong ones are stopped.
        var response = await client.PostAsJsonAsync("api/v1/auth/login", new { email = "admin@platform.com", password = "password123" });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Login_OneAddressUsingItsAttemptsDoesNotBlockAnother()
    {
        var busy = Client(RateLimitTestClients.NewPeer());
        var other = Client(RateLimitTestClients.NewPeer());
        await busy.TryLogins(RateLimitedApiFactory.Login + 1);

        Assert.Equal(HttpStatusCode.Unauthorized, (await other.TryLogin()).StatusCode);
    }

    // ── the other limited entry points ───────────────────────────────────────

    [Fact]
    public async Task Webhook_IsLimited()
    {
        var client = Client(RateLimitTestClients.NewPeer());

        // An unknown provider is acked with 200, so what stops the fourth is the limiter and nothing else.
        for (var i = 0; i < RateLimitedApiFactory.Webhook; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/v1/payments/webhook/nobody", new { })).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await client.PostAsJsonAsync("api/v1/payments/webhook/nobody", new { })).StatusCode);
    }

    [Fact]
    public async Task Cart_AndCheckout_ShareTheStorefrontLimit()
    {
        var client = Client(RateLimitTestClients.NewPeer());
        client.DefaultRequestHeaders.Add("X-Session-ID", $"rl-{Guid.NewGuid():N}");
        client.DefaultRequestHeaders.Add("X-Tenant-ID", ApiFactory.TenantA);
        client.DefaultRequestHeaders.Add("X-Market-ID", ApiFactory.MarketA);

        for (var i = 0; i < RateLimitedApiFactory.Storefront; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/v1/cart")).StatusCode);

        // Another endpoint, same policy, same address: the allowance is one pool, not one per route.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync("api/v1/orders", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("api/v1/cart")).StatusCode);
    }

    [Fact]
    public async Task ImageResizing_IsLimited()
    {
        var client = Client(RateLimitTestClients.NewPeer());

        for (var i = 0; i < RateLimitedApiFactory.Images; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("api/v1/files/resize/t/m/none.jpg?width=10")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("api/v1/files/resize/t/m/none.jpg?width=10")).StatusCode);
    }

    // ── the ceiling per caller ───────────────────────────────────────────────

    [Fact]
    public async Task AnonymousCallers_HaveAPerAddressCeilingOnEverything()
    {
        var client = Client(RateLimitTestClients.NewPeer());

        for (var i = 0; i < RateLimitedApiFactory.Anonymous; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/v1/auth/config")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("api/v1/auth/config")).StatusCode);
    }

    [Fact]
    public async Task AKeyIsCountedAsItself_NotAsTheAddressItCallsFrom()
    {
        var key = _api.AddApiKey(ApiFactory.TenantA, ApiFactory.MarketA);
        var otherKey = _api.AddApiKey(ApiFactory.TenantA, ApiFactory.MarketA);
        var raw = $"raw-{key.Id}";

        var here = RateLimitTestClients.NewPeer();
        var there = RateLimitTestClients.NewPeer();
        var fromHere = _api.ClientWithKey(raw).From(here);
        var fromThere = _api.ClientWithKey(raw).From(there);
        var otherFromHere = _api.ClientWithKey($"raw-{otherKey.Id}").From(here);

        // The key's allowance is shared by every address it is used from...
        for (var i = 0; i < RateLimitedApiFactory.Authenticated - 1; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await fromHere.GetAsync("api/v1/orders")).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await fromThere.GetAsync("api/v1/orders")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await fromHere.GetAsync("api/v1/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await fromThere.GetAsync("api/v1/orders")).StatusCode);

        // ...and a different key behind the same address is not affected (a storefront's server is one address).
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await otherFromHere.GetAsync("api/v1/orders")).StatusCode);

        // None of that was spent from the address's anonymous allowance.
        var anonymous = Client(here);
        for (var i = 0; i < RateLimitedApiFactory.Anonymous; i++)
            Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("api/v1/auth/config")).StatusCode);
    }

    [Fact]
    public async Task ASignedInUser_IsCountedAsThatUser()
    {
        var here = _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA).From(RateLimitTestClients.NewPeer());
        var there = _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA).From(RateLimitTestClients.NewPeer());

        for (var i = 0; i < RateLimitedApiFactory.Authenticated; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await here.GetAsync("api/v1/orders")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await there.GetAsync("api/v1/orders")).StatusCode);
    }

    // ── who the client is, behind a proxy ────────────────────────────────────

    [Fact]
    public async Task ForwardedFor_FromTheOpenInternet_BuysNoNewAllowance()
    {
        var peer = RateLimitTestClients.NewPeer();

        // A caller connecting directly names a different "client" on every request. It is only its own word.
        for (var i = 0; i < RateLimitedApiFactory.Login; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Client(peer, $"203.0.113.{i + 1}").TryLogin()).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Client(peer, "203.0.113.200").TryLogin()).StatusCode);
    }

    [Fact]
    public async Task ForwardedFor_FromAProxyInAPrivateNetwork_IsWhoIsCounted()
    {
        const string proxy = "10.0.0.5";
        const string clientOne = "203.0.113.10", clientTwo = "203.0.113.11";

        var one = Client(proxy, clientOne);
        Assert.All(await one.TryLogins(RateLimitedApiFactory.Login), s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await one.TryLogin()).StatusCode);

        // The proxy carries many clients; one using up its attempts leaves the others theirs.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(proxy, clientTwo).TryLogin()).StatusCode);
    }

    [Fact]
    public async Task ForwardedFor_OnlyTheEntryTheProxyAppendedCounts()
    {
        const string proxy = "10.0.0.6";
        const string realClient = "203.0.113.20";

        await Client(proxy, realClient).TryLogins(RateLimitedApiFactory.Login);

        // The client prepends whatever it likes; the proxy appends the address it actually saw, last.
        var forged = Client(proxy, $"198.51.100.77, {realClient}");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await forged.TryLogin()).StatusCode);
    }

    // ── off, and the shape of the configuration ──────────────────────────────

    [Fact]
    public void TrustedProxyOptions_TrustPrivateNetworksByDefault_AndNoOtherPeer()
    {
        var options = ClientAddress.TrustedProxyOptions(new ClientIpOptions());

        Assert.NotNull(options);
        Assert.Equal(6, options.KnownIPNetworks.Count); // loopback, 10/8, 172.16/12, 192.168/16, ::1, fc00::/7
        Assert.Empty(options.KnownProxies);
        Assert.Equal(1, options.ForwardLimit);
        Assert.Equal(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, options.ForwardedHeaders);
    }

    [Fact]
    public void TrustedProxyOptions_CanTrustExactlyTheNamedProxies()
    {
        var options = ClientAddress.TrustedProxyOptions(new ClientIpOptions
        {
            TrustPrivateNetworks = false,
            KnownProxies = ["203.0.113.9"],
            KnownNetworks = ["198.51.100.0/24"]
        });

        Assert.NotNull(options);
        Assert.Equal([IPAddress.Parse("203.0.113.9")], options.KnownProxies);
        Assert.Single(options.KnownIPNetworks);
    }

    [Fact]
    public void TrustedProxyOptions_ANetworkWrittenAsAHostAddress_IsTheWholeNetwork()
    {
        var options = ClientAddress.TrustedProxyOptions(new ClientIpOptions
        {
            TrustPrivateNetworks = false,
            KnownNetworks = ["203.0.113.77/24"]
        });

        Assert.True(Assert.Single(options!.KnownIPNetworks).Contains(IPAddress.Parse("203.0.113.9")));
    }

    [Fact]
    public void TrustedProxyOptions_NoTrustedProxyAtAll_IsNoForwardingAtAll_NotForwardingFromEveryone()
    {
        // The framework treats empty lists as "no restriction", i.e. trust every caller's header.
        Assert.Null(ClientAddress.TrustedProxyOptions(new ClientIpOptions { TrustPrivateNetworks = false }));
    }

    [Theory]
    [InlineData("KnownProxies", "not-an-ip")]
    [InlineData("KnownNetworks", "10.0.0.0")]       // no prefix length
    [InlineData("KnownNetworks", "ten/8")]
    public void TrustedProxyOptions_AMistypedEntry_StopsTheStartupAndSaysWhere(string setting, string value)
    {
        var options = setting == "KnownProxies"
            ? new ClientIpOptions { KnownProxies = [value] }
            : new ClientIpOptions { KnownNetworks = [value] };

        var ex = Assert.Throws<InvalidOperationException>(() => ClientAddress.TrustedProxyOptions(options));

        Assert.Contains($"ClientIp:{setting}", ex.Message);
        Assert.Contains(value, ex.Message);
    }

    [Fact]
    public void Defaults_AreOn_AndTheShippedSettingsSayTheSame()
    {
        Assert.True(new RateLimitingOptions().Enabled);

        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Equal(new RateLimitingOptions(), RateLimitingOptions.From(shipped));
        Assert.Equal(new ClientIpOptions().TrustPrivateNetworks, ClientIpOptions.From(shipped).TrustPrivateNetworks);
        Assert.Empty(ClientIpOptions.From(shipped).KnownProxies);
        Assert.Empty(ClientIpOptions.From(shipped).KnownNetworks);
    }

    [Fact]
    public void ASetting_OverridesOnlyItself()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Login:PermitLimit"] = "5"
        }).Build();

        var options = RateLimitingOptions.From(configuration);

        Assert.Equal(5, options.Login.PermitLimit);
        Assert.Equal(60, options.Login.WindowSeconds);                       // not in the section: its default
        Assert.Equal(new RateLimitingOptions().Webhook, options.Webhook);   // untouched rule
        Assert.True(options.Enabled);
    }

    [Theory]
    [InlineData("Login:PermitLimit", "0")]
    [InlineData("Webhook:WindowSeconds", "0")]
    [InlineData("Anonymous:PermitLimit", "-5")]
    public void ALimitThatCannotWork_StopsTheStartup_NamingTheRule(string setting, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"RateLimiting:{setting}"] = value
        }).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => RateLimitingOptions.From(configuration));

        Assert.Contains($"RateLimiting:{setting.Split(':')[0]}", ex.Message);
    }

    [Fact]
    public void AnIPv6Caller_IsOneCallerPerSlash64_NotPerAddress()
    {
        var a = ClientAddress.Key(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
        var b = ClientAddress.Key(IPAddress.Parse("2001:db8:1:2::1"));
        var elsewhere = ClientAddress.Key(IPAddress.Parse("2001:db8:1:3::1"));

        Assert.Equal(a, b);
        Assert.NotEqual(a, elsewhere);
        Assert.Equal("2001:db8:1:2::/64", a);
    }

    [Fact]
    public void AnIPv4Caller_IsTheSameWhetherOrNotItArrivesMappedIntoIPv6()
    {
        Assert.Equal("203.0.113.9", ClientAddress.Key(IPAddress.Parse("203.0.113.9")));
        Assert.Equal("203.0.113.9", ClientAddress.Key(IPAddress.Parse("::ffff:203.0.113.9")));
        Assert.Equal("unknown", ClientAddress.Key((IPAddress?)null));
    }
}

/// <summary>With limiting switched off nothing is refused, however much a caller sends.</summary>
[Collection("DataStore")]
public class RateLimitingDisabledTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public RateLimitingDisabledTests(ApiFactory api) => _api = api;

    [Fact]
    public async Task WhenSwitchedOff_NothingIsRefused()
    {
        var client = _api.CreateClient();

        var statuses = await client.TryLogins(30);

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));
    }
}

/// <summary>Nobody trusted: <c>ClientIp:TrustPrivateNetworks</c> off and no proxy named.</summary>
public sealed class NoProxyApiFactory : RateLimitedApiFactory
{
    protected override IEnumerable<KeyValuePair<string, string>> ExtraSettings => [new("ClientIp:TrustPrivateNetworks", "false")];
}

/// <summary>
/// A proxy on a public address, named in the settings, is trusted — and then private networks are not,
/// because the settings said so.
/// </summary>
[Collection("DataStore")]
public class RateLimitingConfiguredProxyTests : IClassFixture<ConfiguredProxyApiFactory>
{
    private readonly ConfiguredProxyApiFactory _api;

    public RateLimitingConfiguredProxyTests(ConfiguredProxyApiFactory api) => _api = api;

    private HttpClient Client(string peer, string forwardedFor) => _api.CreateClient().From(peer, forwardedFor);

    [Fact]
    public async Task ANamedProxy_IsTrusted()
    {
        var one = Client(ConfiguredProxyApiFactory.ProxyAddress, "203.0.113.31");
        await one.TryLogins(RateLimitedApiFactory.Login);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await one.TryLogin()).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Client(ConfiguredProxyApiFactory.ProxyAddress, "203.0.113.32").TryLogin()).StatusCode);
    }

    [Fact]
    public async Task APrivateNetwork_IsNotTrusted_WhenTheSettingsTurnItOff()
    {
        // 10.0.0.9 is no longer a proxy: what it forwards is only its word, so every "client" is it.
        for (var i = 0; i < RateLimitedApiFactory.Login; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Client("10.0.0.9", $"203.0.113.{40 + i}").TryLogin()).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Client("10.0.0.9", "203.0.113.99").TryLogin()).StatusCode);
    }
}

/// <summary>The easy way to get "trust nobody" wrong is to leave the lists empty, which the framework reads as "trust everybody".</summary>
[Collection("DataStore")]
public class RateLimitingNoTrustedProxyTests : IClassFixture<NoProxyApiFactory>
{
    private readonly NoProxyApiFactory _api;

    public RateLimitingNoTrustedProxyTests(NoProxyApiFactory api) => _api = api;

    [Fact]
    public async Task WithNoProxyTrusted_ForwardedForIsNeverBelieved()
    {
        for (var i = 0; i < RateLimitedApiFactory.Login; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await _api.CreateClient().From("10.0.0.20", $"203.0.113.{60 + i}").TryLogin()).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await _api.CreateClient().From("10.0.0.20", "203.0.113.99").TryLogin()).StatusCode);
    }
}
