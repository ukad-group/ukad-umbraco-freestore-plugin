using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Freestore.Api.RateLimiting;

public static class RateLimitingExtensions
{
    /// <summary>
    /// Registers the limiter. The numbers are read when the host starts (not while services are being
    /// registered), so configuration supplied by the host or a test is seen.
    /// </summary>
    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton(provider => RateLimitingOptions.From(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton(provider => ClientIpOptions.From(provider.GetRequiredService<IConfiguration>()));

        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>()
            .Configure<RateLimitingOptions>(Configure);

        return services;
    }

    /// <summary>
    /// Makes the request's remote address and scheme the real client's when it came through a trusted proxy
    /// (see <see cref="ClientAddress"/>).
    /// </summary>
    public static WebApplication UseTrustedProxyHeaders(this WebApplication app)
    {
        var options = ClientAddress.TrustedProxyOptions(app.Services.GetRequiredService<ClientIpOptions>());
        if (options != null) app.UseForwardedHeaders(options); // none trusted: the connection's own address and scheme stand
        return app;
    }

    /// <summary>
    /// Applies the limits. Place it after authentication and authorization, so a caller that proved who it
    /// is counts as that caller and not as an address, and before the controllers that name a policy.
    /// <para>
    /// A request that fails authentication is answered 401 before it gets here and is not counted. That
    /// is cheap work (a hash lookup, a signature check) on keys no one can guess; the expensive thing an
    /// anonymous caller can do, a login, is limited by its own policy.
    /// </para>
    /// </summary>
    public static WebApplication UseApiRateLimiting(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<RateLimitingOptions>();
        if (!settings.Enabled)
        {
            app.Logger.LogWarning("Rate limiting is switched off ({Section}:Enabled is false).", RateLimitingOptions.SectionName);
            return app;
        }

        app.UseRateLimiter();
        return app;
    }

    private static void Configure(RateLimiterOptions options, RateLimitingOptions settings)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = RejectAsync;

        // Everything, before the policy a controller names: an authenticated caller is counted as that API
        // key or user, anyone else per client address.
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            // NameIdentifier is the API key's id for a key and the user's id for a signed-in user.
            if (context.User.Identity?.IsAuthenticated == true && context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } caller)
                return Window($"caller:{caller}", settings.Authenticated);

            return Window($"ip:{ClientAddress.Key(context)}", settings.Anonymous);
        });

        AddPolicyPerAddress(options, RateLimitPolicies.Login, settings.Login);
        AddPolicyPerAddress(options, RateLimitPolicies.Webhook, settings.Webhook);
        AddPolicyPerAddress(options, RateLimitPolicies.Storefront, settings.Storefront);
        AddPolicyPerAddress(options, RateLimitPolicies.Images, settings.Images);
    }

    private static void AddPolicyPerAddress(RateLimiterOptions options, string policy, RateLimitRule rule)
        => options.AddPolicy(policy, context => Window($"ip:{ClientAddress.Key(context)}", rule));

    private static RateLimitPartition<string> Window(string partitionKey, RateLimitRule rule)
        => RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rule.PermitLimit,
            Window = TimeSpan.FromSeconds(rule.WindowSeconds),
            QueueLimit = 0, // refuse at once; a queued request is a held connection
            AutoReplenishment = true
        });

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var response = context.HttpContext.Response;

        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        // The { error } shape the controllers use for their own refusals.
        await response.WriteAsJsonAsync(new { error = "Too many requests. Try again later." }, cancellationToken);
    }
}
