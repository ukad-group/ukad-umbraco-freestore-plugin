using System.Text.Json;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F17: "who changed this product" is written into the version history, so it has to come from the signed-in
/// backoffice session. The plugin used to take it from the request body (<c>versionCreatedBy</c>) and pass it on
/// as <c>X-User-ID</c>, which made the history a place any backoffice user could write anyone's name.
/// </summary>
public class ChangeAuthorTests
{
    private const string SignedInUser = "editor@example.com";
    private const string Forged = "ceo@example.com";

    private sealed record Harness(CategoryPickerApiController Controller, StubProxy Api);

    /// <summary>A controller whose backoffice session is the given user; null for all three means nobody resolved.</summary>
    private static Harness NewController(string? email = SignedInUser, string? username = null, string? name = null, bool signedIn = true)
    {
        var user = Stub.Of<IUser>();
        user.Stub.Handlers["get_Email"] = _ => email;
        user.Stub.Handlers["get_Username"] = _ => username;
        user.Stub.Handlers["get_Name"] = _ => name;

        var security = Stub.Of<IBackOfficeSecurity>();
        security.Stub.Handlers["get_CurrentUser"] = _ => signedIn ? user.Instance : null;

        var accessor = Stub.Of<IBackOfficeSecurityAccessor>();
        accessor.Stub.Handlers["get_BackOfficeSecurity"] = _ => security.Instance;

        var api = Stub.Of<ICommerceApiClient>();
        api.Stub.Handlers["UpdateProductAsync"] = _ => Task.FromResult<(Product?, string?)>((new Product { Name = "Updated" }, null));
        api.Stub.Handlers["CreateProductAsync"] = _ => Task.FromResult<(Product?, string?)>((new Product { Name = "Created" }, null));

        var controller = new CategoryPickerApiController(
            api.Instance,
            Stub.Of<IContentService>().Instance,
            Stub.Of<ICommerceSettingsService>().Instance,
            accessor.Instance);

        return new Harness(controller, api.Stub);
    }

    private static Product ValidProduct(string? claimedAuthor) => new()
    {
        Name = "Trailer",
        Sku = "T-1",
        Price = 100m,
        StockQuantity = 5,
        VersionCreatedBy = claimedAuthor
    };

    /// <summary>A create body as a browser would post it, with whatever the client chose to claim.</summary>
    private static CreateProductRequest CreateBody(string claimedAuthor)
        => JsonSerializer.Deserialize<CreateProductRequest>(
            $$"""{"name":"Probe","sku":"P-1","price":10,"categoryId":"cat-1","versionCreatedBy":"{{claimedAuthor}}"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private static (string UserId, Product Sent) UpdateCall(Harness h)
    {
        var call = Assert.Single(h.Api.Calls, c => c.Method == "UpdateProductAsync");
        return ((string)call.Args[2]!, (Product)call.Args[1]!);
    }

    private static Product CreatedProduct(Harness h)
        => (Product)Assert.Single(h.Api.Calls, c => c.Method == "CreateProductAsync").Args[0]!;

    // ── The author comes from the session, not the body ─────────────────────

    [Fact]
    public async Task UpdateProduct_RecordsTheSignedInUser_NotTheAuthorTheBodyClaims()
    {
        var h = NewController();

        var result = await h.Controller.UpdateProduct("p1", new UpdateProductRequest { Product = ValidProduct(Forged) });

        Assert.IsType<OkObjectResult>(result);
        var (userId, sent) = UpdateCall(h);
        Assert.Equal(SignedInUser, userId);                  // X-User-ID, which the API stores as the version's author
        Assert.Equal(SignedInUser, sent.VersionCreatedBy);   // and nothing the client claimed is forwarded in the body
    }

    [Fact]
    public async Task CreateProduct_RecordsTheSignedInUser_NotTheAuthorTheBodyClaims()
    {
        var h = NewController();

        var result = await h.Controller.CreateProduct(CreateBody(Forged));

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal(SignedInUser, CreatedProduct(h).VersionCreatedBy);
    }

    // ── No session user: the answer is ours, never the client's ─────────────

    [Fact]
    public async Task UpdateProduct_WithNoResolvedUser_RecordsSystem_NotTheClaimedAuthor()
    {
        var h = NewController(signedIn: false);

        await h.Controller.UpdateProduct("p1", new UpdateProductRequest { Product = ValidProduct(Forged) });

        var (userId, sent) = UpdateCall(h);
        Assert.Equal("system", userId);
        Assert.Equal("system", sent.VersionCreatedBy);
    }

    [Fact]
    public async Task CreateProduct_WithNoResolvedUser_RecordsSystem_NotTheClaimedAuthor()
    {
        var h = NewController(signedIn: false);

        await h.Controller.CreateProduct(CreateBody(Forged));

        Assert.Equal("system", CreatedProduct(h).VersionCreatedBy);
    }

    // ── Which identity is written ───────────────────────────────────────────

    [Theory]
    [InlineData("a@example.com", "a-username", "A Name", "a@example.com")]   // the email, as the history has always shown
    [InlineData("", "a-username", "A Name", "a-username")]
    [InlineData("  ", "a-username", "A Name", "a-username")]
    [InlineData(null, null, "A Name", "A Name")]
    [InlineData(null, null, null, "system")]
    public async Task TheRecordedIdentity_IsTheEmail_ThenTheUsername_ThenTheName(
        string? email, string? username, string? name, string expected)
    {
        var h = NewController(email, username, name);

        await h.Controller.UpdateProduct("p1", new UpdateProductRequest { Product = ValidProduct(Forged) });

        Assert.Equal(expected, UpdateCall(h).UserId);
    }
}
