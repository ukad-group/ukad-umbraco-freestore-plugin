using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Freestore.Api.Services;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F04: a category's <c>ParentId</c> and a product's <c>CategoryIds</c> come from the request body and used to be
/// stored as given, so a caller could attach its rows to another tenant's category (which then could not be
/// deleted, which also showed the category exists) and could make a category its own ancestor, which sent
/// <c>GET /products?categoryId=</c> into endless recursion and took the whole API down.
/// <para>
/// A reference is valid when it names a category in the same tenant and the same store; a missing, foreign and
/// other-store category all get the same answer. Only references being added are checked, because a row saved
/// before the check can hold a bad one the screens cannot show, so re-saving it must keep working.
/// </para>
/// </summary>
[Collection("DataStore")]
public class CatalogReferenceTests : IClassFixture<ApiFactory>
{
    private const string OtherStoreOfTenantA = "market-2";

    private readonly ApiFactory _api;

    public CatalogReferenceTests(ApiFactory api) => _api = api;

    // ── helpers ──────────────────────────────────────────────────────────────

    private HttpClient KeyA() => _api.ClientWithKey(ApiFactory.KeyTenantA);

    private static HttpRequestMessage Send(HttpMethod method, string url, object? body = null,
        string tenant = ApiFactory.TenantA, string market = ApiFactory.MarketA)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Tenant-ID", tenant);
        request.Headers.Add("X-Market-ID", market);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private static string NewName() => $"f04-ref-{Guid.NewGuid():N}";

    /// <summary>
    /// Another tenant's category that carries tenant A's store id. The store check alone would let it through, so this
    /// is what shows the tenant is checked on its own. Not data the API produces for a store that exists (creating a
    /// category checks the store's tenant), but nothing in the table forbids it, and a store that does not exist yet
    /// is not checked at all.
    /// </summary>
    private Category AddForeignCategoryWithOurStoreId() => AddCategoryIn(ApiFactory.TenantB, ApiFactory.MarketA);

    /// <summary>A category written straight to the database, so it can be in any store and hold any parent
    /// (including the bad ones that were possible before the check).</summary>
    private Category AddCategoryIn(string tenantId, string marketId, string? parentId = null)
    {
        var category = new Category
        {
            Id = $"f04-ref-cat-{Guid.NewGuid():N}",
            TenantId = tenantId,
            MarketId = marketId,
            Name = NewName(),
            ParentId = parentId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Categories.Add(category);
        db.SaveChanges();
        return category;
    }

    private void SetParent(string categoryId, string? parentId)
    {
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Categories.Single(c => c.Id == categoryId).ParentId = parentId;
        db.SaveChanges();
    }

    private Product AddProductIn(string tenantId, params string[] categoryIds)
    {
        var id = $"f04-ref-prod-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        var product = new Product
        {
            Id = id, TenantId = tenantId, MarketId = ApiFactory.MarketOf(tenantId), Name = NewName(), Price = 10m,
            StockQuantity = 5, Status = "active", CategoryIds = categoryIds.ToList(),
            CreatedAt = now, UpdatedAt = now, VersionCreatedAt = now, VersionCreatedBy = "test"
        };

        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Products.Add(product);
        db.SaveChanges();
        return product;
    }

    /// <summary>A product with two stored versions: version 1 (an old one) and version 2 (the current one).</summary>
    private Product AddProductWithHistory(string tenantId, string[] version1Categories, string[] version2Categories)
    {
        var id = $"f04-ref-hist-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        Product Version(int number, string[] categories) => new()
        {
            Id = id, Version = number, IsCurrentVersion = number == 2, TenantId = tenantId,
            MarketId = ApiFactory.MarketOf(tenantId), Name = NewName(), Price = 10m, StockQuantity = 5, Status = "active",
            CategoryIds = categories.ToList(), CreatedAt = now, UpdatedAt = now, VersionCreatedAt = now, VersionCreatedBy = "test"
        };

        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Products.AddRange(Version(1, version1Categories), Version(2, version2Categories));
        db.SaveChanges();
        return db.Products.AsNoTracking().Single(p => p.Id == id && p.Version == 2);
    }

    private Product CurrentVersionOf(string id) => _api.AllProducts().Single(p => p.Id == id && p.IsCurrentVersion);

    private static async Task<string?> MessageOf(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.TryGetProperty("message", out var message) ? message.GetString() : null;
    }

    private bool CategoryExists(string name) => _api.AllCategories().Any(c => c.Name == name);
    private bool ProductExists(string name) => _api.AllProducts().Any(p => p.Name == name);

    // ── category parent: create ──────────────────────────────────────────────

    [Fact]
    public async Task CreateCategory_UnderAnotherTenantsCategory_IsRefused_AndNothingIsCreated()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name, parentId = foreign.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(CatalogReferences.ParentNotFound, await MessageOf(response));
        Assert.False(CategoryExists(name));
    }

    [Fact]
    public async Task ARefusedAttempt_DoesNotMakeTheForeignCategoryUndeletable()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name = NewName(), parentId = foreign.Id }));

        // Before the check this attempt succeeded, and the owner's delete then answered 400 "has subcategories".
        var delete = await _api.ClientWithKey(ApiFactory.KeyTenantB)
            .SendAsync(Send(HttpMethod.Delete, $"api/v1/categories/{foreign.Id}", tenant: ApiFactory.TenantB, market: ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [Fact]
    public async Task AForeignParentAndAMissingOne_GetTheSameAnswer_SoTheReplyShowsNothing()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var otherStore = AddCategoryIn(ApiFactory.TenantA, OtherStoreOfTenantA);

        var answers = new List<(HttpStatusCode, string?)>();
        foreach (var parentId in new[] { foreign.Id, otherStore.Id, $"missing-{Guid.NewGuid():N}" })
        {
            var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name = NewName(), parentId }));
            answers.Add((response.StatusCode, await MessageOf(response)));
        }

        Assert.All(answers, a => Assert.Equal((HttpStatusCode.BadRequest, CatalogReferences.ParentNotFound), a));
    }

    [Fact]
    public async Task CreateCategory_UnderAnotherTenantsCategory_IsRefusedEvenWhenItSharesTheStoreId()
    {
        var foreign = AddForeignCategoryWithOurStoreId();
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name, parentId = foreign.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(CategoryExists(name));
    }

    [Fact]
    public async Task CreateCategory_UnderAParentOfItsOwnTenantAndStore_Works()
    {
        var parent = _api.AddCategory(ApiFactory.TenantA);
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name, parentId = parent.Id }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(parent.Id, _api.AllCategories().Single(c => c.Name == name).ParentId);
    }

    [Fact]
    public async Task CreateCategory_WithoutAParent_Works()
    {
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/categories", new { name }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ── category parent: update ──────────────────────────────────────────────

    [Fact]
    public async Task UpdateCategory_ToAForeignParent_IsRefused_AndLeavesTheRow()
    {
        var own = _api.AddCategory(ApiFactory.TenantA);
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var before = _api.SnapshotCategory(own.Id);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{own.Id}", new { name = "moved", parentId = foreign.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, _api.SnapshotCategory(own.Id));
    }

    [Fact]
    public async Task UpdateCategory_KeepingAParentFromBeforeTheCheck_StillSaves()
    {
        // A row saved before the check, pointing into another tenant. The screens cannot show that parent, so the
        // user could never remove it: renaming the category must not fail over it.
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var legacy = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: foreign.Id);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{legacy.Id}", new { name = "renamed", parentId = foreign.Id }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("renamed", _api.AllCategories().Single(c => c.Id == legacy.Id).Name);
    }

    [Fact]
    public async Task UpdateCategory_ThatHasABadParent_CannotBeMovedToAnotherBadOne()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var otherForeign = _api.AddCategory(ApiFactory.TenantB);
        var legacy = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: foreign.Id);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{legacy.Id}", new { name = "x", parentId = otherForeign.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UpdateCategory_ThatHasABadParent_CanBeMovedToAGoodOneOrToNone()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var good = _api.AddCategory(ApiFactory.TenantA);
        var legacy = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: foreign.Id);

        var toGood = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{legacy.Id}", new { name = "x", parentId = good.Id }));
        var toNone = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{legacy.Id}", new { name = "x" }));

        Assert.Equal(HttpStatusCode.OK, toGood.StatusCode);
        Assert.Equal(HttpStatusCode.OK, toNone.StatusCode);
        Assert.Null(_api.AllCategories().Single(c => c.Id == legacy.Id).ParentId);
    }

    [Fact]
    public async Task UpdateCategory_ToItselfAsParent_IsRefused()
    {
        var category = _api.AddCategory(ApiFactory.TenantA);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{category.Id}", new { name = "x", parentId = category.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(CatalogReferences.ParentLoop, await MessageOf(response));
        Assert.Null(_api.AllCategories().Single(c => c.Id == category.Id).ParentId);
    }

    [Theory]
    [InlineData(1)] // under its child
    [InlineData(2)] // under its grandchild
    public async Task UpdateCategory_UnderOneOfItsOwnDescendants_IsRefused(int depth)
    {
        var root = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var child = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: root.Id);
        var grandchild = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: child.Id);
        var newParent = depth == 1 ? child : grandchild;

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{root.Id}", new { name = "x", parentId = newParent.Id }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(CatalogReferences.ParentLoop, await MessageOf(response));
        Assert.Null(_api.AllCategories().Single(c => c.Id == root.Id).ParentId);
    }

    [Fact]
    public async Task UpdateCategory_UnderAnotherBranch_Works()
    {
        var a = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var b = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var child = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: a.Id);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/categories/{child.Id}", new { name = "x", parentId = b.Id }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(b.Id, _api.AllCategories().Single(c => c.Id == child.Id).ParentId);
    }

    // ── product categories ───────────────────────────────────────────────────

    [Fact]
    public async Task CreateProduct_InAnotherTenantsCategory_IsRefused_AndNothingIsCreated()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name, price = 5, categoryIds = new[] { foreign.Id } }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"Category not found: {foreign.Id}", await MessageOf(response));
        Assert.False(ProductExists(name));
    }

    [Fact]
    public async Task AForeignCategoryAnOtherStoreOneAndAMissingOne_AreAnsweredTheSameWay()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB).Id;
        var otherStore = AddCategoryIn(ApiFactory.TenantA, OtherStoreOfTenantA).Id;
        var missing = $"missing-{Guid.NewGuid():N}";

        foreach (var id in new[] { foreign, otherStore, missing })
        {
            var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name = NewName(), price = 5, categoryIds = new[] { id } }));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal($"Category not found: {id}", await MessageOf(response)); // the id the caller sent, nothing about where it lives
        }
    }

    [Fact]
    public async Task CreateProduct_InAnotherTenantsCategory_IsRefusedEvenWhenItSharesTheStoreId()
    {
        var foreign = AddForeignCategoryWithOurStoreId();
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name, price = 5, categoryIds = new[] { foreign.Id } }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(ProductExists(name));
    }

    [Fact]
    public async Task CreateProduct_OneBadCategoryAmongGoodOnes_IsRefused()
    {
        var good = _api.AddCategory(ApiFactory.TenantA);
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name, price = 5, categoryIds = new[] { good.Id, foreign.Id } }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(ProductExists(name));
    }

    [Fact]
    public async Task CreateProduct_InCategoriesOfItsOwnTenantAndStore_Works()
    {
        var one = _api.AddCategory(ApiFactory.TenantA);
        var two = _api.AddCategory(ApiFactory.TenantA);
        var name = NewName();

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name, price = 5, categoryIds = new[] { one.Id, two.Id } }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([one.Id, two.Id], _api.AllProducts().Single(p => p.Name == name).CategoryIds);
    }

    [Fact]
    public async Task CreateProduct_WithoutCategories_Works()
    {
        var response = await KeyA().SendAsync(Send(HttpMethod.Post, "api/v1/products", new { name = NewName(), price = 5 }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task UpdateProduct_AddingAForeignCategory_IsRefused_AndWritesNoVersion()
    {
        var own = _api.AddCategory(ApiFactory.TenantA);
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var product = AddProductIn(ApiFactory.TenantA, own.Id);
        var before = _api.SnapshotProduct(product.Id);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/products/{product.Id}", new { name = "x", price = 5, categoryIds = new[] { own.Id, foreign.Id } }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, _api.SnapshotProduct(product.Id)); // not even a new version
    }

    [Fact]
    public async Task UpdateProduct_KeepingACategoryFromBeforeTheCheck_StillSaves_AndCanDropIt()
    {
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var product = AddProductIn(ApiFactory.TenantA, foreign.Id);

        var keep = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/products/{product.Id}", new { name = "renamed", price = 5, categoryIds = new[] { foreign.Id } }));
        var drop = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/products/{product.Id}", new { name = "renamed", price = 5, categoryIds = Array.Empty<string>() }));

        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal(HttpStatusCode.OK, drop.StatusCode);
        Assert.Empty(_api.AllProducts().Single(p => p.Id == product.Id && p.IsCurrentVersion).CategoryIds);
    }

    [Fact]
    public async Task UpdateProduct_AddingACategoryOfItsOwn_Works()
    {
        var own = _api.AddCategory(ApiFactory.TenantA);
        var product = AddProductIn(ApiFactory.TenantA);

        var response = await KeyA().SendAsync(Send(HttpMethod.Put, $"api/v1/products/{product.Id}", new { name = "x", price = 5, categoryIds = new[] { own.Id } }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([own.Id], _api.AllProducts().Single(p => p.Id == product.Id && p.IsCurrentVersion).CategoryIds);
    }

    // ── restoring an old version brings its categories back with it ──────────

    [Fact]
    public async Task RestoreVersion_BringsBackTheCategoriesThatStillExist()
    {
        var kept = _api.AddCategory(ApiFactory.TenantA);
        var product = AddProductWithHistory(ApiFactory.TenantA, [kept.Id], []);

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([kept.Id], CurrentVersionOf(product.Id).CategoryIds);
        Assert.Equal(1, CurrentVersionOf(product.Id).Version);
    }

    [Fact]
    public async Task RestoreVersion_DoesNotPointTheProductAtACategoryThatWasDeletedSince()
    {
        // The delete check looks at current versions only, so a category that only an old version holds can go.
        var gone = _api.AddCategory(ApiFactory.TenantA);
        var stays = _api.AddCategory(ApiFactory.TenantA);
        var product = AddProductWithHistory(ApiFactory.TenantA, [gone.Id, stays.Id], []);
        var delete = await KeyA().SendAsync(Send(HttpMethod.Delete, $"api/v1/categories/{gone.Id}"));
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([stays.Id], CurrentVersionOf(product.Id).CategoryIds);
        Assert.Contains(gone.Id, CurrentVersionOf(product.Id).ChangeNotes); // what was left out is on the record
    }

    [Fact]
    public async Task RestoreVersion_DoesNotBringBackAReferenceIntoAnotherTenant()
    {
        // A version saved before references were checked, naming another tenant's category.
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var own = _api.AddCategory(ApiFactory.TenantA);
        var product = AddProductWithHistory(ApiFactory.TenantA, [own.Id, foreign.Id], []);

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([own.Id], CurrentVersionOf(product.Id).CategoryIds);

        // ...and the foreign category is not "taken": its owner can still delete it.
        var delete = await _api.ClientWithKey(ApiFactory.KeyTenantB)
            .SendAsync(Send(HttpMethod.Delete, $"api/v1/categories/{foreign.Id}", tenant: ApiFactory.TenantB, market: ApiFactory.MarketB));
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [Fact]
    public async Task RestoreVersion_KeepsAReferenceTheCurrentVersionAlreadyHad()
    {
        // Same rule as an update: a reference that is already there is not made worse by the save.
        var foreign = _api.AddCategory(ApiFactory.TenantB);
        var product = AddProductWithHistory(ApiFactory.TenantA, [foreign.Id], [foreign.Id]);

        var response = await KeyA().SendAsync(Send(HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([foreign.Id], CurrentVersionOf(product.Id).CategoryIds);
    }

    [Fact]
    public async Task RestoreVersion_WithNothingToLeaveOut_ChangesNothingButTheFlag()
    {
        var kept = _api.AddCategory(ApiFactory.TenantA);
        var product = AddProductWithHistory(ApiFactory.TenantA, [kept.Id], [kept.Id]);

        await KeyA().SendAsync(Send(HttpMethod.Post, $"api/v1/products/{product.Id}/versions/1/restore"));

        var restored = CurrentVersionOf(product.Id);
        Assert.Equal([kept.Id], restored.CategoryIds);
        Assert.DoesNotContain("Not restored", restored.ChangeNotes ?? string.Empty);
    }

    // ── a loop that is already in the data must not take the API down ────────

    private async Task<List<string>> ProductIdsFilteredBy(string categoryId)
    {
        var response = await KeyA().SendAsync(Send(HttpMethod.Get, $"api/v1/products?categoryId={categoryId}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.ValueKind == JsonValueKind.Array
            ? json.RootElement
            : json.RootElement.GetProperty("products");
        return items.EnumerateArray().Select(p => p.GetProperty("id").GetString()!).ToList();
    }

    [Fact]
    public async Task FilteringByACategoryInALoop_Answers_InsteadOfRecursingUntilTheProcessDies()
    {
        // Rows saved before parents were checked: a category under itself, and two under each other.
        var self = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        SetParent(self.Id, self.Id);
        var a = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var b = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: a.Id);
        SetParent(a.Id, b.Id);
        var inB = AddProductIn(ApiFactory.TenantA, b.Id);
        var inSelf = AddProductIn(ApiFactory.TenantA, self.Id);

        Assert.Contains(inSelf.Id, await ProductIdsFilteredBy(self.Id));
        Assert.Contains(inB.Id, await ProductIdsFilteredBy(a.Id)); // a's descendants include b, once
    }

    [Fact]
    public async Task FilteringByACategory_StillIncludesItsDescendantsAtAnyDepth()
    {
        var root = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var child = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: root.Id);
        var grandchild = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA, parentId: child.Id);
        var sibling = AddCategoryIn(ApiFactory.TenantA, ApiFactory.MarketA);
        var inGrandchild = AddProductIn(ApiFactory.TenantA, grandchild.Id);
        var inSibling = AddProductIn(ApiFactory.TenantA, sibling.Id);

        var ids = await ProductIdsFilteredBy(root.Id);

        Assert.Contains(inGrandchild.Id, ids);
        Assert.DoesNotContain(inSibling.Id, ids);
    }
}
