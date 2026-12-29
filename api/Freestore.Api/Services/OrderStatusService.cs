using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Data.ValueObjects.Order;
using Freestore.Payment;

namespace Freestore.Api.Services;

/// <summary>
/// The single place an order's status transition happens: stock validation, the status write, the
/// tracking number, and the stock reserve/release that goes with it.
/// <para>
/// Both callers route through here — <c>PUT /orders/{id}/status</c> and the payment webhook. Before
/// this existed the webhook wrote <c>Order.Status</c> directly and silently skipped every side
/// effect, so a genuinely paid order never decremented stock while the fake-payment demo paths did.
/// </para>
/// Mutates the order and writes stock; persisting the order itself is the caller's job (they have
/// other fields to save in the same write).
/// </summary>
public static class OrderStatusService
{
    private static DataStore Store => DataStore.Instance;

    /// <summary>
    /// Applies <paramref name="newStatus"/> to <paramref name="order"/>. Returns null on success, or
    /// a message explaining why the transition was refused (only ever insufficient/unknown stock).
    /// </summary>
    public static string? ApplyStatus(Order order, string newStatus, Market? market)
    {
        var settledStatus = market?.Settings?.OrderStatusAfterPayment;

        // Stock follows the lifecycle phase, not the literal "paid": processing, shipped and completed
        // all mean the goods are already reserved, and an order that arrives at any of them from an
        // unpaid status reserves them now. Keying this on IsSettled alone let new → processing skip
        // the reserve and processing → cancelled then release stock that was never taken.
        var wasSettled = StockReserved(order, settledStatus);
        var becomesSettled = PhaseOf(newStatus, settledStatus) is OrderPhase.Paid or OrderPhase.Fulfilled;

        // CRITICAL: validate stock availability before settling a payment. Prevents overselling when
        // stock changed between cart creation and payment.
        if (becomesSettled && !wasSettled)
        {
            foreach (var item in order.Items)
            {
                var error = CheckStock(item);
                if (error != null) return error;
            }
        }

        order.Status = newStatus;

        if (becomesSettled && string.IsNullOrEmpty(order.TrackingNumber))
            order.TrackingNumber = $"TRACK-{order.Id[..Math.Min(8, order.Id.Length)].ToUpper()}";

        if (becomesSettled && !wasSettled)
        {
            AdjustStock(order, decrease: true); // inventory reserved
        }
        else if (wasSettled && PhaseOf(newStatus, settledStatus) == OrderPhase.Cancelled)
        {
            // Inventory released. Refunds deliberately do NOT restore stock — the goods may be
            // damaged or lost.
            AdjustStock(order, decrease: false);
        }

        return null;
    }

    // ── lifecycle rules (D05) ────────────────────────────────────────────────

    /// <summary>
    /// Where a status sits in the order lifecycle. Payment only moves forward: Unpaid → Paid →
    /// Fulfilled, with Cancelled and Refunded as dead ends. <c>Custom</c> is any store-defined status
    /// the platform cannot classify; it is only ever a label, never a way around the rules.
    /// </summary>
    public enum OrderPhase { Unpaid, Paid, Fulfilled, Cancelled, Refunded, Custom }

    public static OrderPhase PhaseOf(string? status, string? settledStatus)
    {
        if (string.IsNullOrWhiteSpace(status)) return OrderPhase.Unpaid;
        if (IsSettled(status, settledStatus)) return OrderPhase.Paid;

        return status.Trim().ToLowerInvariant() switch
        {
            "processing" => OrderPhase.Paid,
            "shipped" or "completed" => OrderPhase.Fulfilled,
            "cancelled" => OrderPhase.Cancelled,
            "refunded" => OrderPhase.Refunded,
            "pending" or "new" or "submitted" or "on-hold" => OrderPhase.Unpaid,
            _ => OrderPhase.Custom
        };
    }

    /// <summary>
    /// The phase the rules judge a transition from. A captured or authorised payment makes an order
    /// paid even while its status label lags (the webhook could not reserve stock). A custom status
    /// carries no phase of its own, so the tracking number — issued the moment an order is settled —
    /// is what remembers that money moved. Known limit: an order moved from shipped into a custom
    /// status is judged as paid, so it can still be cancelled from there.
    /// </summary>
    private static OrderPhase EffectivePhase(Order order, string? settledStatus)
    {
        var phase = PhaseOf(order.Status, settledStatus);
        if (phase is OrderPhase.Fulfilled or OrderPhase.Cancelled or OrderPhase.Refunded) return phase;

        var paymentTaken = PaymentStates.Parse(order.PaymentStatus) is PaymentState.Authorized or PaymentState.Captured;
        var moneyMoved = phase == OrderPhase.Paid
                         || paymentTaken
                         || (phase == OrderPhase.Custom && !string.IsNullOrEmpty(order.TrackingNumber));
        return moneyMoved ? OrderPhase.Paid : OrderPhase.Unpaid;
    }

    /// <summary>Stock was taken for this order and not yet given back.</summary>
    private static bool StockReserved(Order order, string? settledStatus)
    {
        var phase = PhaseOf(order.Status, settledStatus);
        return phase is OrderPhase.Paid or OrderPhase.Fulfilled
               || (phase == OrderPhase.Custom && !string.IsNullOrEmpty(order.TrackingNumber));
    }

    /// <summary>
    /// Whether <c>PUT /orders/{id}</c> may still rebuild this order from the cart: only while it is
    /// genuinely unpaid. A paid, shipped, cancelled or refunded order is a record, not a draft.
    /// </summary>
    public static bool IsUpdatable(Order order, Market? market)
        => EffectivePhase(order, market?.Settings?.OrderStatusAfterPayment) == OrderPhase.Unpaid;

    /// <summary>
    /// Null when <paramref name="order"/> may move to <paramref name="newStatus"/>, otherwise why not
    /// (callers answer 409). Re-asserting the current status is always fine and changes nothing.
    /// Does not touch stock — that is <see cref="ApplyStatus"/>'s job, after this passes.
    /// </summary>
    public static string? CheckTransition(Order order, string newStatus, Market? market)
    {
        if (string.Equals(order.Status, newStatus, StringComparison.OrdinalIgnoreCase)) return null;

        var settled = market?.Settings?.OrderStatusAfterPayment;
        var from = EffectivePhase(order, settled);
        var to = PhaseOf(newStatus, settled);

        string? Refuse(string reason) => $"Order is '{order.Status}' and cannot move to '{newStatus}': {reason}";

        switch (from)
        {
            case OrderPhase.Cancelled:
            case OrderPhase.Refunded:
                return Refuse($"a {order.Status.ToLowerInvariant()} order is final");

            case OrderPhase.Unpaid:
                return to is OrderPhase.Fulfilled or OrderPhase.Refunded
                    ? Refuse("an unpaid order has to be paid first")
                    : null;

            case OrderPhase.Paid:
                return to == OrderPhase.Unpaid
                    ? Refuse("a paid order cannot go back to an unpaid status")
                    : null;

            default: // Fulfilled
                if (to == OrderPhase.Unpaid) return Refuse("a paid order cannot go back to an unpaid status");
                if (to == OrderPhase.Paid) return Refuse("an order that has shipped cannot go back to paid or processing");
                if (to == OrderPhase.Cancelled) return Refuse("a shipped or completed order cannot be cancelled, refund it instead");
                if (order.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)
                    && newStatus.Equals("shipped", StringComparison.OrdinalIgnoreCase))
                    return Refuse("a completed order cannot go back to shipped");
                return null;
        }
    }

    /// <summary>
    /// A store that has defined its statuses only accepts those, plus the codes the platform itself
    /// writes (<c>paid</c> or the store's after-payment status, and <c>pending</c>) so checkout keeps
    /// working when an operator has deleted them. A store with no statuses defined has no vocabulary
    /// to check against. Null when fine, otherwise the message for a 400.
    /// </summary>
    public static string? CheckKnownToStore(string newStatus, Market? market, ICollection<string> storeStatusCodes)
    {
        if (storeStatusCodes.Count == 0) return null;
        if (storeStatusCodes.Contains(newStatus, StringComparer.OrdinalIgnoreCase)) return null;

        var platformOwned = newStatus.Equals("paid", StringComparison.OrdinalIgnoreCase)
                            || newStatus.Equals("pending", StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrWhiteSpace(market?.Settings?.OrderStatusAfterPayment)
                                && newStatus.Equals(market.Settings.OrderStatusAfterPayment, StringComparison.OrdinalIgnoreCase));
        return platformOwned ? null : $"Status '{newStatus}' is not one of this store's order statuses";
    }

    /// <summary>
    /// "Payment settled" means the literal <c>paid</c> status, or whatever this market configured as
    /// its <c>OrderStatusAfterPayment</c>. Honouring the market's own setting is what makes stock
    /// move for a market that calls the state something else (e.g. "processing"); the previous
    /// hardcoded <c>"paid"</c> comparison silently skipped those.
    /// </summary>
    public static bool IsSettled(string? status, string? settledStatus)
        => !string.IsNullOrWhiteSpace(status)
           && (status.Equals("paid", StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrWhiteSpace(settledStatus)
                   && status.Equals(settledStatus, StringComparison.OrdinalIgnoreCase)));

    private static string? CheckStock(OrderItem item)
    {
        var product = Store.GetProducts().FirstOrDefault(p => p.Id == item.ProductId && p.IsCurrentVersion);
        if (product == null)
            return $"Product '{item.ProductName}' not found";

        int availableStock;
        string itemIdentifier;

        if (!string.IsNullOrEmpty(item.VariantId))
        {
            var variant = product.Variants?.FirstOrDefault(v => v.Id == item.VariantId);
            if (variant == null)
                return $"Variant for product '{item.ProductName}' not found";
            availableStock = variant.StockQuantity;
            itemIdentifier = $"{item.ProductName} (SKU: {variant.Sku})";
        }
        else
        {
            if (!product.StockQuantity.HasValue)
                return $"Product '{item.ProductName}' has no stock information";
            availableStock = product.StockQuantity.Value;
            itemIdentifier = $"{item.ProductName} (SKU: {product.Sku})";
        }

        return item.Quantity > availableStock
            ? $"Insufficient stock for {itemIdentifier}. Requested: {item.Quantity}, Available: {availableStock}. Please return to cart to adjust quantities."
            : null;
    }

    private static void AdjustStock(Order order, bool decrease)
    {
        foreach (var item in order.Items)
        {
            var product = Store.GetProducts().FirstOrDefault(p => p.Id == item.ProductId && p.IsCurrentVersion);
            if (product == null) continue;

            if (!string.IsNullOrEmpty(item.VariantId))
            {
                Store.UpdateVariantStock(item.ProductId, item.VariantId, item.Quantity, decrease);
            }
            else if (product.StockQuantity.HasValue)
            {
                Store.UpdateProductStock(item.ProductId, decrease
                    ? Math.Max(0, product.StockQuantity.Value - item.Quantity)
                    : product.StockQuantity.Value + item.Quantity);
            }
        }
    }
}
