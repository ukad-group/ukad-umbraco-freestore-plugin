using Ukad.Freestore.Migrations;
using Microsoft.AspNetCore.Authorization;
using OpenIddict.Validation.AspNetCore;
using Umbraco.Cms.Web.Common.Authorization;

namespace Ukad.Freestore.Security;

/// <summary>
/// Who may call the plugin's backoffice endpoints. Every action of the four controllers names exactly
/// one of these on itself, so the answer to "who can do this?" is on the endpoint and a new endpoint
/// can't be added without picking a tier (<c>CommerceAccessCoverageTests</c> enforces that).
/// <para>
/// This is the plugin's counterpart of the API's <c>AdminOnly</c>/<c>AdminOrApiKey</c> policies: named
/// policies declared in one place and applied by attribute. The section checks reuse the lookup
/// Umbraco's own section policies make (the current user's allowed sections), which is why they
/// follow a change to a user group straight away instead of waiting for a new token.
/// </para>
/// <para>
/// The plugin has no tenant to check: it talks to the API with one key for all backoffice users, so
/// this is the only place that decides which backoffice user may use that key (D03 has no key roles).
/// </para>
/// </summary>
public static class CommerceAccess
{
    /// <summary>
    /// Any logged-in backoffice user. Only for reads that carry nothing secret (default aliases, "a
    /// photo provider is configured", the API URL and tenant id without the key).
    /// </summary>
    public const string BackOffice = AuthorizationPolicies.BackOfficeAccess;

    /// <summary>
    /// The Administrators group. Plugin settings, the photo provider, and everything about payment
    /// providers including reading a stored secret.
    /// </summary>
    public const string Admin = AuthorizationPolicies.RequireAdminAccess;

    /// <summary>
    /// Access to the Content section. What the editors who work on product pages already have: the
    /// pickers and the eCommerce tab (products, categories, photos).
    /// </summary>
    public const string Content = AuthorizationPolicies.SectionAccessContent;

    /// <summary>
    /// Access to the Freestore section: orders, carts, discounts and the store options. The
    /// migration grants the section to Administrators; anyone else gets it from a user group.
    /// </summary>
    public const string Commerce = "Freestore.Access.Commerce";

    /// <summary>
    /// Access to either section, for the few reads both the pickers and the Commerce dashboard make
    /// (the store list, the attribute library, the property templates).
    /// </summary>
    public const string ContentOrCommerce = "Freestore.Access.ContentOrCommerce";

    /// <summary>Every tier an action may name.</summary>
    public static readonly IReadOnlyCollection<string> All =
        new[] { BackOffice, Admin, Content, Commerce, ContentOrCommerce };

    private const string ContentSectionAlias = "content";

    public static void AddPolicies(AuthorizationOptions options)
    {
        AddSectionPolicy(options, Commerce, AddCommerceSectionToAdminGroupMigration.SectionAlias);
        AddSectionPolicy(options, ContentOrCommerce, ContentSectionAlias, AddCommerceSectionToAdminGroupMigration.SectionAlias);
    }

    private static void AddSectionPolicy(AuthorizationOptions options, string name, params string[] sections)
        => options.AddPolicy(name, policy =>
        {
            // The scheme Umbraco's own backoffice policies authenticate with; without it the request
            // would be read with the default (cookie) scheme and every call would be a 401.
            policy.AuthenticationSchemes.Add(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
            policy.RequireAuthenticatedUser();
            policy.Requirements.Add(new SectionAccessRequirement(sections));
        });
}
