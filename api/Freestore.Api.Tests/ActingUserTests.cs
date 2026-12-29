using System.Security.Claims;
using Freestore.Api.Authentication;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F50: the rule that names who made a change. The HTTP side of it is in <c>ProductAuthorTests</c>; these are the
/// edges of the rule itself.
/// </summary>
public class ActingUserTests
{
    private static ClaimsPrincipal Login(string? email = "admin@example.com", string? id = "user-1")
    {
        var claims = new List<Claim>();
        if (email != null) claims.Add(new Claim(ClaimTypes.Email, email));
        if (id != null) claims.Add(new Claim(ClaimTypes.NameIdentifier, id));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static ClaimsPrincipal ApiKey() => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "key-1"),
            new Claim(ClaimTypes.Name, "Plugin key"),
            new Claim(AppClaims.AuthType, AppClaims.AuthTypeApiKey)
        ],
        "ApiKey"));

    // ── A login is named by its claims, whatever the client sends ───────────

    [Fact]
    public void ALogin_IsNamedByItsEmail_AndTheHeaderAndBodyAreIgnored()
        => Assert.Equal("admin@example.com", ActingUser.Resolve(Login(), header: "ceo@example.com", body: "cfo@example.com"));

    [Fact]
    public void ALoginWithoutAnEmail_IsNamedByItsAccountId()
        => Assert.Equal("user-1", ActingUser.Resolve(Login(email: null), header: "ceo@example.com"));

    [Fact]
    public void ALoginWithNeitherEmailNorId_IsSystem_NotTheHeader()
        => Assert.Equal("system", ActingUser.Resolve(Login(email: null, id: null), header: "ceo@example.com"));

    [Fact]
    public void ALoginWithABlankEmail_FallsBackToItsId()
        => Assert.Equal("user-1", ActingUser.Resolve(Login(email: "   "), header: "ceo@example.com"));

    // ── A key is a trusted integration: it names the user it acts for ───────

    [Fact]
    public void AnApiKey_UsesTheHeaderFirst_ThenTheBody_ThenSystem()
    {
        Assert.Equal("header@example.com", ActingUser.Resolve(ApiKey(), "header@example.com", "body@example.com"));
        Assert.Equal("body@example.com", ActingUser.Resolve(ApiKey(), null, "body@example.com"));
        Assert.Equal("body@example.com", ActingUser.Resolve(ApiKey(), "   ", "body@example.com"));
        Assert.Equal("system", ActingUser.Resolve(ApiKey(), null, null));
        Assert.Equal("system", ActingUser.Resolve(ApiKey(), "", ""));
    }

    [Fact]
    public void AnApiKeysAssertedName_IsTrimmedAndCapped()
    {
        Assert.Equal("a@example.com", ActingUser.Resolve(ApiKey(), "  a@example.com  "));

        var capped = ActingUser.Resolve(ApiKey(), new string('x', ActingUser.MaxLength + 100));
        Assert.Equal(ActingUser.MaxLength, capped.Length);
    }

    // ── Nobody to name ──────────────────────────────────────────────────────

    [Fact]
    public void AnAnonymousCaller_IsSystem_WhateverItSends()
    {
        Assert.Equal("system", ActingUser.Resolve(new ClaimsPrincipal(new ClaimsIdentity()), "ceo@example.com", "cfo@example.com"));
        Assert.Equal("system", ActingUser.Resolve(null, "ceo@example.com"));
    }

    /// <summary>The marker claim must come from a signed token or the key handler, so a client cannot claim it.</summary>
    [Fact]
    public void TheApiKeyMarker_OnlyCountsOnAnAuthenticatedPrincipal()
    {
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AppClaims.AuthType, AppClaims.AuthTypeApiKey)]));   // no authentication type: not authenticated

        Assert.Equal("system", ActingUser.Resolve(unauthenticated, "ceo@example.com"));
    }
}
