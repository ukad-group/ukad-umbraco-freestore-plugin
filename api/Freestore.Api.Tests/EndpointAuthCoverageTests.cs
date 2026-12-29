using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// The API has no fallback authorization policy: an action with neither <c>[Authorize]</c> nor
/// <c>[AllowAnonymous]</c> is simply open — which is how <c>GET /orders/{id}</c> and
/// <c>PUT /orders/{id}/status</c> shipped (F03). Turning on a default-deny policy is a wide change
/// (the storefront reads, the cart, login and the webhook are all meant to be open), so this test is
/// the cheaper guard: every controller action must state what it wants, or sit on an explicit list of
/// endpoints known to be open by omission.
/// <para>
/// New endpoint fails here until its author decides. The list only shrinks: an entry whose endpoint
/// is now protected, or gone, fails too, so it can't quietly go stale.
/// </para>
/// </summary>
[Collection("DataStore")]
public class EndpointAuthCoverageTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public EndpointAuthCoverageTests(ApiFactory api) => _api = api;

    /// <summary>
    /// Open today because no attribute says otherwise. Format: "METHOD route". Each endpoint belongs
    /// to one of two groups, and the difference matters — the second group is a backlog, not a
    /// decision. Prefer replacing an entry with an explicit attribute over adding one.
    /// </summary>
    private static readonly HashSet<string> KnownOpenByOmission = new(StringComparer.Ordinal)
    {
        // ── Open on purpose (should become an explicit [AllowAnonymous] when next touched) ──────

        // Login has to be reachable without a session; /config only says whether demo logins exist.
        "POST api/v1/Auth/login",
        "GET api/v1/Auth/config",

        // The cart is the visitor's own, identified by X-Session-ID — anonymous storefront by design.
        "GET api/v1/Cart",
        "POST api/v1/Cart/items",
        "PUT api/v1/Cart/items/{itemId}",
        "DELETE api/v1/Cart/items/{itemId}",
        "DELETE api/v1/Cart",

        // Checkout. Anonymous by design, so the CALLER picks the tenant (X-Tenant-ID) — a known gap
        // that only authenticated storefront keys can close (F04 / D03), not an oversight.
        "POST api/v1/Orders",

        // Static catalog of the provider settings schemas — no secrets in it.
        "GET api/v1/payments/providers",

        // ── Open with NO decision recorded — real gaps, each needs an owner ─────────────────────
        // (none left today: Orders, Markets, keys, catalog, statuses, tenants, discounts and files
        // all state their authentication. A new gap goes here, with the reason, rather than staying silent.)
    };

    [Fact]
    public void EveryControllerEndpoint_StatesItsAuthentication_OrIsOnTheKnownOpenList()
    {
        var openByOmission = ControllerEndpoints()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() == null
                        && e.Metadata.GetOrderedMetadata<IAuthorizeData>().Count == 0)
            .SelectMany(Describe)
            .ToHashSet(StringComparer.Ordinal);

        var newlyOpen = openByOmission.Except(KnownOpenByOmission).Order().ToList();
        var noLongerOpen = KnownOpenByOmission.Except(openByOmission).Order().ToList();

        Assert.True(newlyOpen.Count == 0,
            "These endpoints state no authentication, so anyone can call them. Add [Authorize] — or " +
            "[AllowAnonymous] if it is public on purpose. Only if it must stay open for now, add it to " +
            $"{nameof(KnownOpenByOmission)} with the reason:\n  " + string.Join("\n  ", newlyOpen));

        Assert.True(noLongerOpen.Count == 0,
            $"These {nameof(KnownOpenByOmission)} entries no longer match an open endpoint (protected now, " +
            "renamed or removed). Delete them from the list:\n  " + string.Join("\n  ", noLongerOpen));
    }

    private IEnumerable<RouteEndpoint> ControllerEndpoints()
    {
        _api.CreateClient(); // make sure the host is up
        return _api.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() != null);
    }

    private static IEnumerable<string> Describe(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"];
        return methods.Select(method => $"{method} {endpoint.RoutePattern.RawText}");
    }
}
