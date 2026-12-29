using System.Reflection;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Ukad.Freestore.Tests;

/// <summary>
/// Who may call which plugin endpoint (F12). The controllers only demanded a logged-in backoffice user,
/// so any editor could read orders and payment secrets by calling the API directly; the Commerce
/// section was hidden in the UI only.
/// <para>
/// The API has <c>EndpointAuthCoverageTests</c> for the same reason: a new endpoint must not be open by
/// accident. Here every action names exactly one tier (<see cref="CommerceAccess"/>), and the table
/// below is the agreed answer for each. Adding an endpoint fails the first test until it is given a
/// tier, then the second until the table says which.
/// </para>
/// </summary>
public class CommerceAccessCoverageTests
{
    private static readonly Type[] Controllers =
    {
        typeof(CommerceAdminApiController),
        typeof(CategoryPickerApiController),
        typeof(CommerceSettingsApiController),
        typeof(PhotoProviderApiController),
    };

    // "VERB route" → the tier that action must carry
    private static readonly (string Tier, string[] Actions)[] Agreed =
    {
        // Administrators group only: the plugin's connection settings, the photo provider, and anything
        // that changes payment providers or reads a stored secret
        (CommerceAccess.Admin, new[]
        {
            "POST settings", "POST settings/test",
            "POST photo-provider/settings", "POST photo-provider/test",
            "PUT payment-providers/{alias}", "DELETE payment-providers/{alias}",
            "GET payment-providers/{alias}/secrets/{key}",
            "PUT active-payment-provider", "PUT order-status-after-payment",
            "PUT payment-providers/{alias}/surcharge", "DELETE payment-providers/{alias}/surcharge",
        }),

        // The Freestore section: what the dashboard shows and edits
        (CommerceAccess.Commerce, new[]
        {
            "GET orders", "GET orders/stats", "GET orders/{orderId}", "PUT orders/{orderId}/status", "GET carts",
            "GET order-statuses", "POST order-statuses", "PUT order-statuses/{id}", "DELETE order-statuses/{id}",
            "PUT property-templates", "PUT attributes", "GET attribute-presets", "PUT attribute-presets",
            "GET discounts", "POST discounts", "PUT discounts/{id}", "DELETE discounts/{id}",
            "GET payment-providers/catalog", "GET payment-providers",
            "GET countries", "GET tax-classes", "PUT tax-classes", "GET currencies", "PUT currencies",
            "GET market-countries", "PUT market-countries", "GET currency-presets", "GET shipping-methods",
        }),

        // The Content section: the pickers and the eCommerce tab on a product page
        (CommerceAccess.Content, new[]
        {
            "GET categories", "GET categories/{id}", "POST categories",
            "GET products/{categoryId}", "PUT products/{id}", "POST products/{id}/delete", "POST products",
            "GET products-for-node/{nodeKey}", "GET products-for-parent/{parentKey}", "GET nodes/{nodeKey}/effective-store", "GET product/{productId}",
            "GET photo-provider/photos", "POST photo-provider/upload",
        }),

        // Read by both the pickers and the Commerce dashboard
        (CommerceAccess.ContentOrCommerce, new[]
        {
            "GET markets", "GET attributes", "GET property-templates",
        }),

        // Nothing secret in the answer: default aliases, whether a photo provider is set, and the
        // settings without the API key (apiKeySet only, F13)
        (CommerceAccess.BackOffice, new[]
        {
            "GET settings", "GET settings/defaults", "GET photo-provider/settings",
        }),
    };

    private static IEnumerable<(MethodInfo Method, string Key)> Actions()
        => Controllers
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Select(m => (Method: m, Http: m.GetCustomAttribute<HttpMethodAttribute>()))
            .Where(x => x.Http is not null)
            .Select(x => (x.Method, Key: $"{x.Http!.HttpMethods.Single()} {x.Http.Template}"));

    private static string? TierOf(MethodInfo action)
    {
        var policies = action.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).ToList();
        return policies.Count == 1 ? policies[0] : null;
    }

    [Fact]
    public void Every_action_names_exactly_one_tier_on_itself()
    {
        var offenders = Actions()
            .Where(a => TierOf(a.Method) is not { } tier || !CommerceAccess.All.Contains(tier))
            .Select(a => $"{a.Method.DeclaringType!.Name}.{a.Method.Name} ({a.Key})")
            .ToList();

        Assert.True(offenders.Count == 0,
            "Actions without a CommerceAccess tier of their own (the class-level BackOfficeAccess is not a decision):\n  "
            + string.Join("\n  ", offenders));
    }

    [Fact]
    public void The_agreed_table_covers_every_action_and_nothing_else()
    {
        var agreed = Agreed.SelectMany(t => t.Actions).ToList();
        var actual = Actions().Select(a => a.Key).ToList();

        Assert.Empty(agreed.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.Empty(actual.Except(agreed));   // an action nobody has agreed a tier for
        Assert.Empty(agreed.Except(actual));   // a row for an endpoint that no longer exists
        Assert.True(actual.Count >= 56);
    }

    public static IEnumerable<object[]> EveryAgreedAction()
        => Agreed.SelectMany(t => t.Actions.Select(a => new object[] { a, t.Tier }));

    [Theory]
    [MemberData(nameof(EveryAgreedAction))]
    public void Each_action_carries_the_agreed_tier(string action, string expectedTier)
    {
        var found = Actions().Single(a => a.Key == action);

        Assert.Equal(expectedTier, TierOf(found.Method));
    }

    [Fact]
    public void Payment_secrets_and_plugin_settings_are_admin_only()
    {
        // The two findings behind F12, stated on their own so a table edit can't quietly relax them
        foreach (var action in new[]
                 {
                     "GET payment-providers/{alias}/secrets/{key}", "PUT payment-providers/{alias}",
                     "POST settings", "POST settings/test", "POST photo-provider/test",
                 })
        {
            Assert.Equal(CommerceAccess.Admin, TierOf(Actions().Single(a => a.Key == action).Method));
        }
    }
}
