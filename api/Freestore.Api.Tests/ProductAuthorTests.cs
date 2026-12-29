using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data;
using Freestore.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F50: who a product version names as its author. The API took it from the <c>X-User-ID</c> header
/// (update, restore) and from the body's <c>VersionCreatedBy</c> (create) as given, so any logged-in admin could
/// write anyone's name into the history by sending a header. A login is now named from its own claims; an API key
/// is a trusted integration (the Umbraco plugin names the backoffice user it acts for), so the name it asserts is
/// kept.
/// </summary>
[Collection("DataStore")]
public class ProductAuthorTests : IClassFixture<ApiFactory>
{
    private const string Forged = "ceo@example.com";

    /// <summary>The email claim <see cref="ApiFactory"/> puts on every JWT it mints.</summary>
    private const string LoginEmail = "user@example.com";

    private readonly ApiFactory _api;

    public ProductAuthorTests(ApiFactory api) => _api = api;

    private HttpClient Login() => _api.ClientWithJwt(UserRoles.TenantAdmin, ApiFactory.TenantA);

    private HttpClient Key() => _api.ClientWithKey(ApiFactory.KeyTenantA);

    private static async Task<HttpResponseMessage> Send(
        HttpClient client, HttpMethod method, string url, string? json = null, string? userIdHeader = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (userIdHeader != null) request.Headers.Add("X-User-ID", userIdHeader);
        return await client.SendAsync(request);
    }

    /// <summary>A create body; the author field is left out entirely when there is no claim (a null would be a 400).</summary>
    private static string NewProductBody(string? claimedAuthor)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = "F50 probe",
            ["price"] = 10,
            ["tenantId"] = ApiFactory.TenantA,
            ["marketId"] = ApiFactory.MarketA
        };
        if (claimedAuthor != null) body["versionCreatedBy"] = claimedAuthor;
        return JsonSerializer.Serialize(body);
    }

    private static string EditBody(string name) => JsonSerializer.Serialize(new { name, price = 11, stockQuantity = 5, status = "active" });

    private static async Task<string> Field(HttpResponseMessage response, string name)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty(name).GetString() ?? "";
    }

    private string CurrentAuthor(string productId)
    {
        using var scope = _api.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Products.AsNoTracking()
            .Single(p => p.Id == productId && p.IsCurrentVersion).VersionCreatedBy;
    }

    // ── Create ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_AsALogin_RecordsTheLoginsOwnEmail_NotTheBodysClaim()
    {
        var response = await Send(Login(), HttpMethod.Post, "api/v1/products", NewProductBody(Forged));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(LoginEmail, await Field(response, "versionCreatedBy"));
    }

    [Fact]
    public async Task Create_AsAnApiKey_KeepsTheNameTheKeyHolderAsserts()
    {
        var response = await Send(Key(), HttpMethod.Post, "api/v1/products", NewProductBody("plugin-user@example.com"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("plugin-user@example.com", await Field(response, "versionCreatedBy"));
    }

    [Fact]
    public async Task Create_AsAnApiKey_PrefersTheHeaderOverTheBody()
    {
        var response = await Send(Key(), HttpMethod.Post, "api/v1/products", NewProductBody("from-body@example.com"), "from-header@example.com");

        Assert.Equal("from-header@example.com", await Field(response, "versionCreatedBy"));
    }

    [Fact]
    public async Task Create_AsAnApiKey_WithNoNameAsserted_RecordsSystem()
    {
        var response = await Send(Key(), HttpMethod.Post, "api/v1/products", NewProductBody(null));

        Assert.Equal("system", await Field(response, "versionCreatedBy"));
    }

    // ── Update ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Update_AsALogin_RecordsTheLoginsOwnEmail_NotTheHeader()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        var response = await Send(Login(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("edited"), Forged);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(LoginEmail, CurrentAuthor(product.Id));
    }

    [Fact]
    public async Task Update_AsAnApiKey_KeepsTheNameTheKeyHolderAsserts()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        await Send(Key(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("edited"), "plugin-user@example.com");

        Assert.Equal("plugin-user@example.com", CurrentAuthor(product.Id));
    }

    [Fact]
    public async Task Update_AsAnApiKey_WithNoNameAsserted_RecordsSystem()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        await Send(Key(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("edited"));

        Assert.Equal("system", CurrentAuthor(product.Id));
    }

    /// <summary>The name is stored and returned in lists, so a client cannot make it arbitrarily large.</summary>
    [Fact]
    public async Task Update_AsAnApiKey_CapsAnOversizedName()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);

        await Send(Key(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("edited"), new string('x', 1000));

        Assert.Equal(256, CurrentAuthor(product.Id).Length);
    }

    // ── Restore ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Restore_AsALogin_NamesTheLoginsOwnEmail_NotTheHeader()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);
        await Send(Login(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("v2"));

        var response = await Send(Login(), HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore", userIdHeader: Forged);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var notes = await Field(response, "changeNotes");
        Assert.Contains($"Restored by {LoginEmail}", notes);
        Assert.DoesNotContain(Forged, notes);
    }

    [Fact]
    public async Task Restore_AsAnApiKey_NamesTheNameTheKeyHolderAsserts()
    {
        var product = _api.AddProduct(ApiFactory.TenantA);
        await Send(Key(), HttpMethod.Put, $"api/v1/products/{product.Id}", EditBody("v2"));

        var response = await Send(Key(), HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore", userIdHeader: "plugin-user@example.com");

        Assert.Contains("Restored by plugin-user@example.com", await Field(response, "changeNotes"));
    }
}
