namespace Freestore.Api.RateLimiting;

/// <summary>At most <see cref="PermitLimit"/> requests per caller in each <see cref="WindowSeconds"/>-second window.</summary>
public sealed record RateLimitRule
{
    public int PermitLimit { get; init; }
    public int WindowSeconds { get; init; } = 60;
}

/// <summary>
/// The <c>RateLimiting</c> configuration section. On by default: a deployment that changes nothing is
/// protected, and one that needs different numbers (or none) says so in configuration.
/// <para>
/// The defaults are deliberately generous. They are a ceiling against floods and guessing, not a quota:
/// the storefront calls this API from its own server, so many shoppers can share one address, and a
/// limit that real traffic reaches would turn into an outage. Tighten them where the traffic is known.
/// </para>
/// </summary>
public sealed record RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; init; } = true;

    /// <summary>Every request from a caller that has not authenticated, per client address.</summary>
    public RateLimitRule Anonymous { get; init; } = new() { PermitLimit = 1200 };

    /// <summary>Every request from an authenticated caller, per API key or per user.</summary>
    public RateLimitRule Authenticated { get; init; } = new() { PermitLimit = 3000 };

    /// <summary><c>POST auth/login</c>, per client address. Each attempt costs a bcrypt verification.</summary>
    public RateLimitRule Login { get; init; } = new() { PermitLimit = 10 };

    /// <summary>The payment webhook, per client address. Gateways retry a refusal, so this only has to stop floods.</summary>
    public RateLimitRule Webhook { get; init; } = new() { PermitLimit = 300 };

    /// <summary>The anonymous cart and <c>POST orders</c>, per client address. Each can create a row.</summary>
    public RateLimitRule Storefront { get; init; } = new() { PermitLimit = 600 };

    /// <summary>Anonymous image resizing, per client address. Each uncached request decodes and re-encodes an image.</summary>
    public RateLimitRule Images { get; init; } = new() { PermitLimit = 600 };

    private IEnumerable<(string Name, RateLimitRule Rule)> Rules =>
    [
        (nameof(Anonymous), Anonymous), (nameof(Authenticated), Authenticated), (nameof(Login), Login),
        (nameof(Webhook), Webhook), (nameof(Storefront), Storefront), (nameof(Images), Images)
    ];

    /// <summary>Reads and checks the section. A bad value stops the startup rather than limiting at a wrong number.</summary>
    public static RateLimitingOptions From(IConfiguration configuration)
    {
        var options = configuration.GetSection(SectionName).Get<RateLimitingOptions>() ?? new RateLimitingOptions();

        foreach (var (name, rule) in options.Rules)
        {
            if (rule is null || rule.PermitLimit < 1 || rule.WindowSeconds < 1)
            {
                throw new InvalidOperationException(
                    $"Invalid rate limit '{SectionName}:{name}': PermitLimit and WindowSeconds must both be at least 1 " +
                    $"(set '{SectionName}:Enabled' to false to switch rate limiting off).");
            }
        }

        return options;
    }
}

/// <summary>The names the controllers use in <c>[EnableRateLimiting]</c>.</summary>
public static class RateLimitPolicies
{
    public const string Login = "login";
    public const string Webhook = "webhook";
    public const string Storefront = "storefront";
    public const string Images = "images";
}
