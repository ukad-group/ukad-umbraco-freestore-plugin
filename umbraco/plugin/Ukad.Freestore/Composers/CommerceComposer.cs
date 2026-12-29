using Ukad.Freestore.ContentFinders;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Migrations;
using Ukad.Freestore.Security;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Web.Common.ApplicationBuilder;

namespace Ukad.Freestore.Composers;

/// <summary>
/// Registers eCommerce plugin services and components
/// </summary>
public class CommerceComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        // Register HTTP client
        builder.Services.AddHttpClient("FreestoreApi", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // The connection test takes its address from the request, so it gets a client that refuses
        // metadata/link-local addresses and never follows a redirect (F14)
        builder.Services.AddHttpClient(OutboundRequestGuard.TestClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(OutboundRequestGuard.CreateHandler);

        // Register services
        builder.Services.AddScoped<ICommerceSettingsService, CommerceSettingsService>();
        builder.Services.AddScoped<ICommerceApiClient, CommerceApiClient>();
        // Storefront image URL builder — applies the configured crop + focal point at render time
        builder.Services.AddScoped<IProductImageUrlHelper, ProductImageUrlHelper>();

        // Photo provider settings (external photo sources; one active at a time, resolved by settings key).
        // The providers themselves come from add-on packages (Ukad.Freestore.AzureBlob registers its own);
        // with none installed the Photo Provider tab says so.
        builder.Services.AddScoped<PhotoProviderSettingsService>();

        // Who may call which backoffice endpoint: the tiers an action names (see CommerceAccess)
        builder.Services.AddAuthorization(CommerceAccess.AddPolicies);
        builder.Services.AddSingleton<IAuthorizationHandler, SectionAccessHandler>();

        // Note: API controllers with [MapToApi] attribute are automatically discovered by Umbraco
        // No manual registration needed

        // Register content finder for product URL routing
        // Note: ContentFinderByUrl is obsolete in Umbraco 17, using ContentFinderByUrlNew
        builder.ContentFinders()
            .InsertBefore<ContentFinderByUrlNew, ProductContentFinder>();

        // Grant the Freestore section to the Administrators group on first boot
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, CommerceMigrationHandler>();
    }
}
