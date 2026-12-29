using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data.Common;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F01 / F04: a market belongs to one tenant, and nobody may read or change it from another. Before
/// this, every <c>{id}</c> action trusted the id in the URL — so any API key, or any backoffice login,
/// could read another store's payment-provider secret, repoint its payments, or rewrite its tax and
/// catalog settings. The boundary is the tenant (D03), not the market: a key serves every store of its
/// own tenant.
/// <para>
/// Driven over HTTP through the real pipeline, because who may call what is decided by the
/// authentication schemes and policies, not by the controller method. Every case gets its own market,
/// and every "refused" case also checks the stored market did not change — a 404 that still applied
/// the write would be a lie.
/// </para>
/// <para>
/// F09: the seven reads of a market's settings (templates, shipping, leasing, tax classes, currencies,
/// countries, attribute presets) used to be <c>[AllowAnonymous]</c>, so they were open to the world and
/// to every tenant. They are <c>AdminOrApiKey</c> like the rest — the plugin reads them with its key —
/// and are in the table below, so the tenant rules above apply to them too.
/// </para>
/// </summary>
[Collection("DataStore")]
public class MarketEndpointIsolationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public MarketEndpointIsolationTests(ApiFactory api) => _api = api;

    private const string Attr = ApiFactory.MarketAttributeId;
    private const string Preset = ApiFactory.MarketPresetId;

    /// <summary>The seven reads that were <c>[AllowAnonymous]</c> before F09 (route after the market id).</summary>
    private static readonly string[] SettingsReads =
        ["/property-templates", "/shipping-methods", "/leasing-periods", "/tax-classes", "/currencies", "/countries", "/attribute-presets"];

    /// <summary>
    /// Every action that takes a market id. (label, method, route after the market id,
    /// JSON body, whether the route also accepts an API key — i.e. is <c>AdminOrApiKey</c>, not <c>AdminOnly</c>.)
    /// Bodies are valid for their DTO: an invalid one would be answered 400 before the action runs,
    /// which would hide a missing tenant check behind the wrong status.
    /// </summary>
    private static readonly (string Label, string Method, string Suffix, string? Body, bool KeyAllowed)[] Routes =
    [
        // AdminOnly — a backoffice JWT only
        ("get market",               "GET",    "",                                       null,                                      false),
        ("update market",            "PUT",    "",                                       """{"name":"hijacked"}""",                 false),
        ("deactivate market",        "DELETE", "",                                       null,                                      false),
        ("reactivate market",        "POST",   "/reactivate",                            null,                                      false),
        ("put property-templates",   "PUT",    "/property-templates",                    """{"templates":[]}""",                    false),
        ("put shipping-methods",     "PUT",    "/shipping-methods",                      """{"methods":[]}""",                      false),
        ("put leasing-periods",      "PUT",    "/leasing-periods",                       """{"periods":[]}""",                      false),
        ("add attribute-preset",     "POST",   "/attribute-presets",                     """{"id":"p2","name":"N","alias":"n"}""",  false),
        ("update attribute-preset",  "PUT",    $"/attribute-presets/{Preset}",           """{"name":"N","alias":"n"}""",            false),
        ("delete attribute-preset",  "DELETE", $"/attribute-presets/{Preset}",           null,                                      false),
        ("put attribute-presets",    "PUT",    "/attribute-presets",                     """{"presets":[]}""",                      false),

        // AdminOrApiKey — a backoffice JWT or any valid API key (the plugin's way in)
        ("get payment-providers",    "GET",    "/payment-providers",                     null,                                      true),
        ("put payment-provider",     "PUT",    "/payment-providers/nets-easy",           """{"liveSecretKey":"attacker-key"}""",    true),
        ("get payment secret",       "GET",    "/payment-providers/nets-easy/secrets/liveSecretKey", null,                          true),
        ("delete payment-provider",  "DELETE", "/payment-providers/nets-easy",           null,                                      true),
        ("set active provider",      "PUT",    "/active-payment-provider",               """{"alias":"nets-easy"}""",               true),
        ("set status after payment", "PUT",    "/order-status-after-payment",            """{"code":"shipped"}""",                  true),
        ("put surcharge",            "PUT",    "/payment-providers/nets-easy/surcharge", """{"amount":5}""",                       true),
        ("delete surcharge",         "DELETE", "/payment-providers/nets-easy/surcharge", null,                                      true),
        ("put tax-classes",          "PUT",    "/tax-classes",                           """{"taxClasses":[],"taxRate":0.99}""",    true),
        ("put currencies",           "PUT",    "/currencies",                            """{"currencies":[]}""",                   true),
        ("put countries",            "PUT",    "/countries",                             """{"countries":[]}""",                    true),
        ("get attributes",           "GET",    "/attributes",                            null,                                      true),
        ("add attribute",            "POST",   "/attributes",                            """{"name":"N","alias":"n"}""",            true),
        ("update attribute",         "PUT",    $"/attributes/{Attr}",                    """{"name":"N","alias":"n"}""",            true),
        ("delete attribute",         "DELETE", $"/attributes/{Attr}",                    null,                                      true),
        ("put attributes",           "PUT",    "/attributes",                            """{"attributes":[]}""",                   true),

        // AdminOrApiKey since F09 — read-only settings of the market, used by the plugin and both admins
        .. SettingsReads.Select(suffix => ($"get {suffix.TrimStart('/')}", "GET", suffix, (string?)null, true)),
    ];

    public static IEnumerable<object[]> AllRoutes() => Routes.Select(r => new object[] { r.Label, r.Method, r.Suffix, r.Body! });

    public static IEnumerable<object[]> KeyRoutes() => Routes.Where(r => r.KeyAllowed).Select(r => new object[] { r.Label, r.Method, r.Suffix, r.Body! });

    private static HttpRequestMessage Request(string method, string marketId, string suffix, string? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"api/v1/admin/markets/{marketId}{suffix}");
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    // ── no caller at all ─────────────────────────────────────────────────────

    /// <summary>F09: with no credentials every action answers 401 — including the seven reads that
    /// used to be open — and the market is left as it was.</summary>
    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task NoCredentials_Is401_AndLeavesTheMarketAlone(string label, string method, string suffix, string? body)
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var before = _api.SnapshotMarket(market.Id);

        var response = await _api.CreateClient().SendAsync(Request(method, market.Id, suffix, body));

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{label}: expected 401, got {(int)response.StatusCode}");
        Assert.DoesNotContain(ApiFactory.PaymentSecretOf(market.Id), await response.Content.ReadAsStringAsync());
        Assert.Equal(before, _api.SnapshotMarket(market.Id));
    }

    // ── a caller from another tenant ─────────────────────────────────────────
    // 404, not 403: the answer must not confirm that someone else's market id exists (as with orders).

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfAnotherTenant_Is404_AndLeavesTheMarketAlone(string label, string method, string suffix, string? body)
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var before = _api.SnapshotMarket(market.Id);

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantB)
            .SendAsync(Request(method, market.Id, suffix, body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.DoesNotContain(ApiFactory.PaymentSecretOf(market.Id), await response.Content.ReadAsStringAsync());
        Assert.Equal(before, _api.SnapshotMarket(market.Id));
    }

    [Theory]
    [MemberData(nameof(KeyRoutes))]
    public async Task ApiKeyOfAnotherTenant_Is404_AndLeavesTheMarketAlone(string label, string method, string suffix, string? body)
    {
        var market = _api.AddMarket(ApiFactory.TenantA);
        var before = _api.SnapshotMarket(market.Id);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB)
            .SendAsync(Request(method, market.Id, suffix, body));

        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{label}: expected 404, got {(int)response.StatusCode}");
        Assert.DoesNotContain(ApiFactory.PaymentSecretOf(market.Id), await response.Content.ReadAsStringAsync());
        Assert.Equal(before, _api.SnapshotMarket(market.Id));
    }

    /// <summary>The headline of F01, spelled out: the one request that returns a live gateway key.</summary>
    [Fact]
    public async Task PaymentSecret_KeyOfAnotherTenant_IsNeverReturned()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantB)
            .GetAsync($"api/v1/admin/markets/{market.Id}/payment-providers/nets-easy/secrets/liveSecretKey");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(ApiFactory.PaymentSecretOf(market.Id), await response.Content.ReadAsStringAsync());
    }

    /// <summary>A login that names no tenant and isn't a superadmin has access to nothing — fail closed.</summary>
    [Fact]
    public async Task BackofficeLoginWithoutATenant_Is404()
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, tenantId: null).GetAsync($"api/v1/admin/markets/{market.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── the owner and the superadmin still work ──────────────────────────────
    // The plugin and both admins call these with their own tenant's credential; refusing them would
    // be a worse bug than the one being fixed.

    [Theory]
    [MemberData(nameof(AllRoutes))]
    public async Task BackofficeLoginOfTheMarketsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA)
            .SendAsync(Request(method, market.Id, suffix, body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    [Theory]
    [MemberData(nameof(KeyRoutes))]
    public async Task ApiKeyOfTheMarketsTenant_Succeeds(string label, string method, string suffix, string? body)
    {
        var market = _api.AddMarket(ApiFactory.TenantA);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .SendAsync(Request(method, market.Id, suffix, body));

        Assert.True(response.IsSuccessStatusCode, $"{label}: expected success, got {(int)response.StatusCode}");
    }

    /// <summary>One key drives every store of its tenant (multi-store Umbraco) — so a market other than
    /// the key's own default one must work too.</summary>
    [Fact]
    public async Task ApiKey_ReachesAnotherMarketOfItsOwnTenant()
    {
        var market = _api.AddMarket(ApiFactory.TenantA); // the key's default market is market-1, not this one

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA)
            .GetAsync($"api/v1/admin/markets/{market.Id}/payment-providers/nets-easy/secrets/liveSecretKey");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(ApiFactory.PaymentSecretOf(market.Id), json.RootElement.GetProperty("value").GetString());
    }

    [Fact]
    public async Task SuperAdmin_ReachesAnyTenantsMarket()
    {
        var marketOfA = _api.AddMarket(ApiFactory.TenantA);
        var marketOfB = _api.AddMarket(ApiFactory.TenantB);
        var superAdmin = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null); // a superadmin carries no tenant

        Assert.Equal(HttpStatusCode.OK, (await superAdmin.GetAsync($"api/v1/admin/markets/{marketOfA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await superAdmin.GetAsync($"api/v1/admin/markets/{marketOfB.Id}/payment-providers")).StatusCode);
    }

    // ── listing ──────────────────────────────────────────────────────────────
    // The list used to filter on whatever tenantId the client sent, and on nothing when it sent none.

    [Fact]
    public async Task List_BackofficeLogin_SeesOnlyItsOwnTenantsMarkets()
    {
        _api.AddMarket(ApiFactory.TenantA); // something foreign to leak

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantB).GetAsync("api/v1/admin/markets?limit=1000");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (tenants, total) = await ReadList(response);
        Assert.NotEmpty(tenants);
        Assert.All(tenants, t => Assert.Equal(ApiFactory.TenantB, t));
        Assert.Equal(_api.AllMarkets().Count(m => m.TenantId == ApiFactory.TenantB), total);
    }

    [Fact]
    public async Task List_AskingForAnotherTenant_Is403()
    {
        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantB)
            .GetAsync($"api/v1/admin/markets?tenantId={ApiFactory.TenantA}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task List_SuperAdmin_SeesEveryTenant_OrTheOneAskedFor()
    {
        _api.AddMarket(ApiFactory.TenantA);
        var superAdmin = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

        var (_, all) = await ReadList(await superAdmin.GetAsync("api/v1/admin/markets?limit=1000"));
        var (tenants, forB) = await ReadList(await superAdmin.GetAsync($"api/v1/admin/markets?tenantId={ApiFactory.TenantB}&limit=1000"));

        Assert.Equal(_api.AllMarkets().Count, all);
        Assert.All(tenants, t => Assert.Equal(ApiFactory.TenantB, t));
        Assert.Equal(_api.AllMarkets().Count(m => m.TenantId == ApiFactory.TenantB), forB);
    }

    private static async Task<(List<string> Tenants, int Total)> ReadList(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tenants = json.RootElement.GetProperty("data").EnumerateArray()
            .Select(m => m.GetProperty("tenantId").GetString()!).ToList();
        return (tenants, json.RootElement.GetProperty("total").GetInt32());
    }

    // ── creating ─────────────────────────────────────────────────────────────

    /// <summary>The tenant used to be whatever the body said, so one tenant could plant a market
    /// (with its own settings) inside another's.</summary>
    [Fact]
    public async Task Create_ForAnotherTenant_Is403_AndCreatesNothing()
    {
        var id = $"f01-planted-{Guid.NewGuid():N}";

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantB)
            .PostAsync("api/v1/admin/markets", Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantA}}","name":"Planted","code":"PLANTED"}"""));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_api.SnapshotMarket(id));
    }

    [Fact]
    public async Task Create_ForItsOwnTenant_Succeeds()
    {
        var id = $"f01-own-{Guid.NewGuid():N}";

        var response = await _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantB)
            .PostAsync("api/v1/admin/markets", Json($$"""{"id":"{{id}}","tenantId":"{{ApiFactory.TenantB}}","name":"Own","code":"OWN"}"""));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(_api.SnapshotMarket(id));
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
