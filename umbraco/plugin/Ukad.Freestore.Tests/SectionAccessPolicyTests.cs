using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Security.Principal;
using Ukad.Freestore.Migrations;
using Ukad.Freestore.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Validation.AspNetCore;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Security.Authorization;
using UmbracoUser = Umbraco.Cms.Core.Models.Membership.User;

namespace Ukad.Freestore.Tests;

/// <summary>
/// The two section tiers (F12): the Freestore section, and "Content or Commerce". They are evaluated
/// against real Umbraco <see cref="UmbracoUser"/>s so what is checked is the sections the user's groups
/// allow, which is what Umbraco's own section policies look at.
/// </summary>
public class SectionAccessPolicyTests
{
    private const string Commerce = AddCommerceSectionToAdminGroupMigration.SectionAlias;

    /// <summary>Resolves an Umbraco user from the principal's name, the way the real helper resolves it from the token.</summary>
    private sealed class FakeAuthorizationHelper : IAuthorizationHelper
    {
        public Dictionary<string, IUser> Users { get; } = new();

        public IUser GetUmbracoUser(IPrincipal currentUser)
            => TryGetUmbracoUser(currentUser, out var user) ? user : throw new InvalidOperationException("Not an Umbraco user");

        public bool TryGetUmbracoUser(IPrincipal currentUser, [NotNullWhen(true)] out IUser? user)
        {
            user = null;
            return currentUser.Identity?.Name is { } name && Users.TryGetValue(name, out user);
        }
    }

    private readonly FakeAuthorizationHelper _helper = new();
    private readonly IAuthorizationService _authorization;

    public SectionAccessPolicyTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(CommerceAccess.AddPolicies);
        services.AddSingleton<IAuthorizationHandler, SectionAccessHandler>();
        services.AddSingleton<IAuthorizationHelper>(_helper);
        _authorization = services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private ClaimsPrincipal SignedInUserWithSections(params string[] sections)
    {
        var name = $"user-{_helper.Users.Count}";
        SetSections(name, sections);
        return Principal(name);
    }

    private void SetSections(string name, params string[] sections)
    {
        var group = new ReadOnlyUserGroup(1, Guid.NewGuid(), "Group", null, null, null, "group",
            Array.Empty<int>(), sections, new HashSet<string>(), new HashSet<IGranularPermission>(), true);
        _helper.Users[name] = new UmbracoUser(new GlobalSettings(), 1, name, $"{name}@example.com", name, "pw", null,
            new[] { group }, Array.Empty<int>(), Array.Empty<int>());
    }

    private static ClaimsPrincipal Principal(string name)
        => new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, name) }, authenticationType: "test"));

    private async Task<bool> Allows(string policy, ClaimsPrincipal user)
        => (await _authorization.AuthorizeAsync(user, policy)).Succeeded;

    [Theory]
    //   sections the user's groups allow          Commerce  ContentOrCommerce
    [InlineData(new[] { Commerce },                true,     true)]
    [InlineData(new[] { "content" },               false,    true)]
    [InlineData(new[] { "content", Commerce },     true,     true)]
    [InlineData(new[] { "media", "settings" },     false,    false)]
    [InlineData(new string[0],                     false,    false)]
    public async Task A_user_passes_according_to_the_sections_their_groups_allow(
        string[] sections, bool commerce, bool contentOrCommerce)
    {
        var user = SignedInUserWithSections(sections);

        Assert.Equal(commerce, await Allows(CommerceAccess.Commerce, user));
        Assert.Equal(contentOrCommerce, await Allows(CommerceAccess.ContentOrCommerce, user));
    }

    [Fact]
    public async Task A_principal_that_is_not_an_Umbraco_user_is_refused()
    {
        // e.g. a token for a member or a service account: signed in, but no backoffice user behind it
        var stranger = Principal("nobody-in-umbraco");

        Assert.False(await Allows(CommerceAccess.Commerce, stranger));
        Assert.False(await Allows(CommerceAccess.ContentOrCommerce, stranger));
    }

    [Fact]
    public async Task An_unauthenticated_principal_is_refused_even_if_a_user_is_found_for_it()
    {
        SignedInUserWithSections(Commerce);
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "user-0") })); // no authentication type

        Assert.False(await Allows(CommerceAccess.Commerce, anonymous));
    }

    [Fact]
    public async Task Removing_a_section_from_the_user_takes_effect_on_the_next_check()
    {
        var user = SignedInUserWithSections(Commerce);
        Assert.True(await Allows(CommerceAccess.Commerce, user));

        // The group loses the section; the same token is presented again
        SetSections(user.Identity!.Name!, "content");

        Assert.False(await Allows(CommerceAccess.Commerce, user));
    }

    [Theory]
    [InlineData(CommerceAccess.Commerce)]
    [InlineData(CommerceAccess.ContentOrCommerce)]
    public void The_policies_authenticate_with_the_scheme_Umbraco_s_backoffice_policies_use(string policy)
    {
        // Without it the call is read with the default (cookie) scheme and every request is a 401
        var options = new AuthorizationOptions();
        CommerceAccess.AddPolicies(options);

        Assert.Contains(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme, options.GetPolicy(policy)!.AuthenticationSchemes);
    }
}
