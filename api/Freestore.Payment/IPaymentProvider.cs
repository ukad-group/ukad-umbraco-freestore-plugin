using Freestore.Data.Entities;

namespace Freestore.Payment;

/// <summary>
/// A pluggable payment gateway. Register one implementation per gateway (each with a unique
/// <see cref="Alias"/>); markets pick which one to use via <c>MarketSettings.PaymentProvider</c>.
/// The generic pipeline knows nothing about any concrete gateway — see the docs at
/// docs/PAYMENT-PROVIDERS.md for how to add one.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>Stable identifier a market stores to select this provider (e.g. "nets-easy").</summary>
    string Alias { get; }

    /// <summary>Self-description (display name + settings fields) so UIs can list and configure it.</summary>
    PaymentProviderDescriptor Descriptor { get; }

    /// <summary>
    /// Starts a payment for an order. Returns the redirect URL (and provider payment id) the
    /// customer should be sent to, or <c>null</c> if the provider is not configured for the
    /// market or the gateway rejected the request.
    /// </summary>
    Task<PaymentCreationResult?> CreatePaymentAsync(PaymentCreationContext context);

    /// <summary>
    /// True when the request genuinely came from this gateway. Implementations are free to use the
    /// raw body, headers, merchant credentials or the per-payment secret — schemes differ wildly
    /// (shared token in a header, HMAC over the body, HMAC over selected fields, a verification API
    /// call), so the pipeline only asks for a verdict.
    /// <para>
    /// Default: refuse. The webhook endpoint is anonymous and calls this for every request, whether or
    /// not the provider issued a <see cref="PaymentCreationResult.WebhookSecret"/>; a <c>false</c> is
    /// answered with 401 and nothing in the body is applied. So a gateway with no verification written
    /// for it cannot settle orders: its payments stay unpaid until verification is implemented. A
    /// gateway that genuinely offers nothing to check must say so by overriding this to return
    /// <c>true</c>, which makes accepting anyone's "paid" a decision in that provider's code, not an
    /// omission.
    /// </para>
    /// </summary>
    Task<bool> VerifyWebhookAsync(WebhookContext context) => Task.FromResult(false);

    /// <summary>
    /// Parses this provider's webhook request into zero or more payment events. A list because some
    /// gateways batch events for several payments into one POST; empty when the body carries nothing
    /// actionable. Implementations may call their gateway's API (using credentials from
    /// <see cref="WebhookContext.ResolveSettings"/>) when the body alone doesn't carry the state.
    /// </summary>
    Task<IReadOnlyList<WebhookResult>> HandleWebhookAsync(WebhookContext context);
}
