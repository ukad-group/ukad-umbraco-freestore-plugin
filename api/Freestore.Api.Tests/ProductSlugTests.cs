using System.Net;
using System.Text;
using System.Text.Json;
using Freestore.Data;
using Freestore.Data.Common;
using Freestore.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F08: the Umbraco plugin looks a product up by the slug in its URL (<c>GET products/by-slug/{slug}</c>), and the API
/// had neither the route nor a slug to look up. A slug now names a product within one store: unique among its live
/// products, shared by all versions, freed by a delete.
/// </summary>
public class ProductSlugUnitTests
{
    [Theory]
    [InlineData("Blue Mug", "blue-mug")]
    [InlineData("  Café  Crème!! ", "cafe-creme")]
    [InlineData("Laptop XYZ-15\"", "laptop-xyz-15")]
    [InlineData("--already--slug--", "already-slug")]
    [InlineData("Кава", "")]            // nothing Latin left: the caller picks a fallback
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void Normalize_GivesLowercaseAsciiWithSingleHyphens(string? text, string expected)
        => Assert.Equal(expected, ProductSlugs.Normalize(text));

    [Fact]
    public void Normalize_CutsToTheMaximumWithoutATrailingHyphen()
    {
        var slug = ProductSlugs.Normalize(new string('a', 79) + " b");

        Assert.True(slug.Length <= ProductSlugs.MaxLength);
        Assert.False(slug.EndsWith('-'));
    }

    [Fact]
    public void MakeUnique_AddsTheFirstFreeNumber_AndFallsBackWhenThereIsNothingToUse()
    {
        var taken = new HashSet<string> { "mug", "mug-2" };

        Assert.Equal("mug-3", ProductSlugs.MakeUnique("Mug", taken.Contains));
        Assert.Equal("cup", ProductSlugs.MakeUnique("Cup", taken.Contains));
        Assert.Equal("product", ProductSlugs.MakeUnique("Кава", taken.Contains));
    }

    // ───────────────────────── schema + backfill on an existing database ─────────────────────────

    [Fact]
    public void EnsureProductSlugColumn_AddsTheColumnToAnOldDatabaseInPlace_AndRepeats()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE Products (Id TEXT NOT NULL, Version INTEGER NOT NULL, TenantId TEXT, MarketId TEXT)");
        Execute(connection, "INSERT INTO Products (Id, Version, TenantId, MarketId) VALUES ('p1', 1, 't', 'm')");

        using var context = ContextOver(connection);
        SchemaUpgrader.EnsureProductSlugColumn(context);
        SchemaUpgrader.EnsureProductSlugColumn(context); // every start

        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM Products WHERE Slug IS NULL"));
        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_Products_TenantId_MarketId_Slug'"));
    }

    [Fact]
    public void Backfill_GivesEveryVersionOfAProductItsCurrentVersionsSlug_AndKeepsThemUniquePerStore()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        using var context = ContextOver(connection);
        context.Database.EnsureCreated();

        context.Products.AddRange(
            Row("a", 1, "Old name", current: false),
            Row("a", 2, "Blue Mug", current: true),
            Row("b", 1, "Blue Mug", current: true),                       // same name, same store
            Row("c", 1, "Blue Mug", current: true, market: "market-2"),   // same name, other store
            Row("d", 1, "Blue Mug", current: true, status: "deleted"),    // deleted still gets one
            Row("e", 1, "Kept", current: true, slug: "my-own-slug"));
        context.SaveChanges();

        var assigned = ProductSlugs.Backfill(context);
        context.ChangeTracker.Clear();
        var slugs = context.Products.ToList();

        Assert.Equal(5, assigned); // a×2, b, c, d (e had one)
        string Slug(string id, int version) => slugs.Single(p => p.Id == id && p.Version == version).Slug!;

        Assert.Equal("blue-mug", Slug("a", 2));
        Assert.Equal("blue-mug", Slug("a", 1));           // old version: the product's slug, not its old name's
        Assert.Equal("blue-mug-2", Slug("b", 1));
        Assert.Equal("blue-mug", Slug("c", 1));           // another store starts again
        Assert.Equal("blue-mug-3", Slug("d", 1));
        Assert.Equal("my-own-slug", Slug("e", 1));

        // Safe to run on every start.
        Assert.Equal(0, ProductSlugs.Backfill(context));
    }

    private static Product Row(string id, int version, string name, bool current, string market = "market-1",
        string status = "active", string? slug = null) => new()
    {
        Id = id,
        TenantId = "tenant-a",
        MarketId = market,
        Name = name,
        Price = 1m,
        Status = status,
        Version = version,
        IsCurrentVersion = current,
        Slug = slug,
        CreatedAt = new DateTime(2026, 1, 1).AddMinutes(version),
        UpdatedAt = new DateTime(2026, 1, 1),
    };

    private static FreestoreDbContext ContextOver(SqliteConnection connection)
        => new(new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite(connection).Options);

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}

/// <summary>The endpoint and the create/update rules, over HTTP through the real pipeline.</summary>
[Collection("DataStore")]
public class ProductSlugEndpointTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public ProductSlugEndpointTests(ApiFactory api) => _api = api;

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);

    private static string Unique(string name) => $"{name} {Guid.NewGuid():N}"[..(name.Length + 9)];

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Read(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<JsonElement> Create(HttpClient client, string name, string? slug = null, string? categories = null,
        string market = ApiFactory.MarketA)
    {
        var slugPart = slug == null ? "" : $",\"slug\":\"{slug}\"";
        var categoryPart = categories == null ? "" : $",\"categoryIds\":[{categories}]";
        var response = await client.PostAsync("/api/v1/products",
            Json($$"""{"tenantId":"tenant-a","marketId":"{{market}}","name":"{{name}}","price":10{{slugPart}}{{categoryPart}}}"""));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Read(response);
    }

    private static string BySlug(string slug, string market = ApiFactory.MarketA, string? category = null)
        => $"/api/v1/products/by-slug/{slug}?marketId={market}" + (category == null ? "" : $"&categoryId={category}");

    // ═════════════════════════════════ create ═════════════════════════════════

    [Fact]
    public async Task Create_WithoutASlug_DerivesOneFromTheName_AndNumbersTheNextSameName()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var name = Unique("Slug Mug");
        var expected = ProductSlugs_Normalize(name);

        var first = await Create(client, name);
        var second = await Create(client, name);

        Assert.Equal(expected, first.GetProperty("slug").GetString());
        Assert.Equal(expected + "-2", second.GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Create_WithASlug_NormalizesIt_AndRefusesOneThatIsTaken()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var slug = ProductSlugs_Normalize(Unique("my slug"));

        var created = await Create(client, "Whatever", $"  {slug.ToUpperInvariant()}  ");
        Assert.Equal(slug, created.GetProperty("slug").GetString());

        var again = await client.PostAsync("/api/v1/products",
            Json($$"""{"tenantId":"tenant-a","marketId":"market-1","name":"Other","price":10,"slug":"{{slug}}"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Contains(slug, (await Read(again)).GetProperty("message").GetString());

        var empty = await client.PostAsync("/api/v1/products",
            Json("""{"tenantId":"tenant-a","marketId":"market-1","name":"Other","price":10,"slug":"!!!"}"""));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task TheSameSlugIsFineInAnotherStore()
    {
        var other = _api.AddMarket(ApiFactory.TenantA);
        var client = LoginOf(ApiFactory.TenantA);
        var slug = ProductSlugs_Normalize(Unique("twin"));

        await Create(client, "One", slug);
        var second = await Create(client, "Two", slug, market: other.Id);

        Assert.Equal(slug, second.GetProperty("slug").GetString());
    }

    // ═════════════════════════════════ by-slug ═════════════════════════════════

    [Fact]
    public async Task BySlug_ReturnsTheProduct_ToALoginAndToAKeyOfItsTenant()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var created = await Create(client, Unique("Findable"));
        var slug = created.GetProperty("slug").GetString()!;

        var byLogin = await client.GetAsync(BySlug(slug));
        Assert.Equal(HttpStatusCode.OK, byLogin.StatusCode);
        Assert.Equal(created.GetProperty("id").GetString(), (await Read(byLogin)).GetProperty("id").GetString());

        var byKey = await _api.ClientWithKey(ApiFactory.KeyTenantA).GetAsync(BySlug(slug));
        Assert.Equal(HttpStatusCode.OK, byKey.StatusCode);
    }

    [Fact]
    public async Task BySlug_IsTheSame404_ForMissingForeignAndOtherStore()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var slug = (await Create(client, Unique("Private"))).GetProperty("slug").GetString()!;

        var missing = await client.GetAsync(BySlug("no-such-slug"));
        var otherTenant = await LoginOf(ApiFactory.TenantB).GetAsync(BySlug(slug));
        var otherTenantsStore = await LoginOf(ApiFactory.TenantB).GetAsync(BySlug(slug, ApiFactory.MarketB));
        var otherStore = await client.GetAsync(BySlug(slug, _api.AddMarket(ApiFactory.TenantA).Id));

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherTenantsStore.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherStore.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
        // Same body too, bar the per-request trace id: the reply says nothing about where the slug lives.
        Assert.Equal(WithoutTrace(await missing.Content.ReadAsStringAsync()), WithoutTrace(await otherStore.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task BySlug_NeedsAStore_AndAnAnonymousCallerIsRefused()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var slug = (await Create(client, Unique("Scoped"))).GetProperty("slug").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/products/by-slug/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.CreateClient().GetAsync(BySlug(slug))).StatusCode);
    }

    [Fact]
    public async Task BySlug_AllowsASuperAdmin_WhoNamesNoTenant()
    {
        var slug = (await Create(LoginOf(ApiFactory.TenantA), Unique("Super"))).GetProperty("slug").GetString()!;
        var superAdmin = _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null);

        Assert.Equal(HttpStatusCode.OK, (await superAdmin.GetAsync(BySlug(slug))).StatusCode);
    }

    [Fact]
    public async Task BySlug_WithACategory_NeedsTheProductToBeInItOrBelowIt()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var parent = _api.AddCategory(ApiFactory.TenantA);
        var child = _api.AddCategory(ApiFactory.TenantA);
        var elsewhere = _api.AddCategory(ApiFactory.TenantA);
        SetParent(child.Id, parent.Id);

        var slug = (await Create(client, Unique("Categorised"), categories: $"\"{child.Id}\"")).GetProperty("slug").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(BySlug(slug, category: child.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(BySlug(slug, category: parent.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(BySlug(slug, category: elsewhere.Id))).StatusCode);
    }

    // ═════════════════════════════ update, delete, restore ═════════════════════════════

    [Fact]
    public async Task Update_WithoutASlug_KeepsTheCurrentOne_AndANewOneFreesTheOld()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var created = await Create(client, Unique("Renamed"));
        var id = created.GetProperty("id").GetString()!;
        var slug = created.GetProperty("slug").GetString()!;

        var kept = await client.PutAsync($"/api/v1/products/{id}", Json("""{"name":"Totally new name","price":12}"""));
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal(slug, (await Read(kept)).GetProperty("slug").GetString());

        var changed = await client.PutAsync($"/api/v1/products/{id}", Json("""{"name":"Totally new name","price":12,"slug":"fresh-slug-f08"}"""));
        Assert.Equal("fresh-slug-f08", (await Read(changed)).GetProperty("slug").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(BySlug(slug))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(BySlug("fresh-slug-f08"))).StatusCode);

        // the old one is free again
        var reuse = await Create(client, "Reuses it", slug);
        Assert.Equal(slug, reuse.GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Update_RefusesASlugAnotherProductHas()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var taken = (await Create(client, Unique("Holder"))).GetProperty("slug").GetString()!;
        var id = (await Create(client, Unique("Wants it"))).GetProperty("id").GetString()!;

        var response = await client.PutAsync($"/api/v1/products/{id}",
            Json($$"""{"name":"Wants it","price":10,"slug":"{{taken}}"}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Delete_FreesTheSlug_AndItCannotBeFoundAnyMore()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var created = await Create(client, Unique("Short lived"));
        var slug = created.GetProperty("slug").GetString()!;

        await client.DeleteAsync($"/api/v1/products/{created.GetProperty("id").GetString()}");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(BySlug(slug))).StatusCode);
        Assert.Equal(slug, (await Create(client, "Takes over", slug)).GetProperty("slug").GetString());
    }

    [Fact]
    public async Task Restore_KeepsTheCurrentSlug_NotTheOldVersionsOne()
    {
        var client = LoginOf(ApiFactory.TenantA);
        var created = await Create(client, Unique("Restorable"));
        var id = created.GetProperty("id").GetString()!;
        var firstSlug = created.GetProperty("slug").GetString()!;

        await client.PutAsync($"/api/v1/products/{id}", Json("""{"name":"Restorable v2","price":10,"slug":"second-slug-f08"}"""));
        var restored = await client.PostAsync($"/api/v1/products/{id}/versions/1/restore", null);

        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal("second-slug-f08", (await Read(restored)).GetProperty("slug").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(BySlug("second-slug-f08"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(BySlug(firstSlug))).StatusCode);
    }

    // ─────────────────────────────────────── helpers ───────────────────────────────────────

    private static string WithoutTrace(string body)
        => System.Text.RegularExpressions.Regex.Replace(body, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"\"");

    private static string ProductSlugs_Normalize(string text) => ProductSlugs.Normalize(text);

    private void SetParent(string categoryId, string parentId)
    {
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Categories.Single(c => c.Id == categoryId).ParentId = parentId;
        db.SaveChanges();
    }
}
