using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Data.ValueObjects.Order;
using Freestore.Data.ValueObjects.Tenant;
using Freestore.Api.Authentication;
using Freestore.Api.RateLimiting;
using Freestore.Api.DTOs.Requests.Orders;
using Freestore.Api.Services;
using Freestore.Payment;

namespace Freestore.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class OrdersController : ControllerBase
{
    private readonly DataStore _store = DataStore.Instance;

    /// <summary>The order, if it belongs to a tenant the caller may touch (else null → 404, like a missing one).</summary>
    private Order? FindOrder(string id) => _store.GetOrder(id).OnlyIfAccessibleBy(User, o => o.TenantId);

    [Authorize]
    [HttpGet]
    public ActionResult GetOrders(
        [FromHeader(Name = "X-Tenant-ID")] string? tenantId,
        [FromHeader(Name = "X-Market-ID")] string? marketId,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] OrderFilterRequest? filter = null)
    {
        // The tenant comes from the credential, not from the header: the header used to be the only
        // filter, so leaving it off listed every tenant's orders.
        if (!TenantAccess.TryResolveTenant(User, tenantId, out tenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var query = OrdersOfStore(tenantId, marketId);

        if (!string.IsNullOrEmpty(status))
            query = query.Where(o => o.Status.Equals(status, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(search))
        {
            var q = search.ToLower();
            query = query.Where(o =>
                (o.OrderNumber?.ToLower().Contains(q) ?? false) ||
                (o.Customer?.FullName?.ToLower().Contains(q) ?? false) ||
                (o.Customer?.Email?.ToLower().Contains(q) ?? false));
        }

        // The advanced filter (customer / order / order-line criteria) narrows before paging, so it
        // applies to the whole result set rather than whichever page the caller happens to be on.
        if (filter != null)
        {
            query = filter.Apply(query);
        }

        var sorted = query.OrderByDescending(o => o.CreatedAt).ToList();
        var totalCount = sorted.Count;
        var orders = sorted.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return Ok(new { orders, totalCount, page, pageSize });
    }

    /// <summary>
    /// Order figures for the backoffice Analytics view, over every order of the store (not one page of the list):
    /// counts per status, pending orders, and revenue from completed orders. Scoped exactly like the list above.
    /// </summary>
    [Authorize]
    [HttpGet("stats")]
    public ActionResult<OrderStatsResponse> GetOrderStats(
        [FromHeader(Name = "X-Tenant-ID")] string? tenantId,
        [FromHeader(Name = "X-Market-ID")] string? marketId)
    {
        if (!TenantAccess.TryResolveTenant(User, tenantId, out tenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return Ok(OrderStatistics.Compute(OrdersOfStore(tenantId, marketId)));
    }

    /// <summary>The caller's tenant's orders (every tenant's for a superadmin with no tenant), of one store if given.</summary>
    private IEnumerable<Order> OrdersOfStore(string? tenantId, string? marketId)
    {
        var query = _store.GetAllOrders().AsEnumerable();

        if (!string.IsNullOrEmpty(tenantId))
            query = query.Where(o => o.TenantId == tenantId);

        if (!string.IsNullOrEmpty(marketId))
            query = query.Where(o => o.MarketId == marketId);

        return query;
    }

    /// <summary>
    /// Checkout. Anonymous on purpose — the storefront cart it turns into an order is the visitor's own
    /// (<c>X-Session-ID</c>), and the cart endpoints are anonymous too.
    /// <para>
    /// The price of that is that the <b>caller chooses the tenant</b> (<c>X-Tenant-ID</c>): with no
    /// authenticated principal here (the default scheme is JWT-only, so even an <c>X-API-Key</c> is never
    /// evaluated on an endpoint without <c>[Authorize]</c>) there is nothing to compare the header against.
    /// Closing that needs authenticated storefront keys — tracked as F04 / D03, not an oversight. The
    /// endpoint-auth coverage test lists this as open on purpose.
    /// </para>
    /// </summary>
    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.Storefront)]
    public ActionResult<Order> CreateOrder(
        [FromBody] CreateOrderRequest request,
        [FromHeader(Name = "X-Tenant-ID")] string? tenantId,
        [FromHeader(Name = "X-Market-ID")] string? marketId)
    {
        var cart = _store.GetOrCreateCart(request.SessionId, tenantId ?? "tenant-a", marketId ?? "market-1");
        if (cart.Items.Count == 0)
        {
            return BadRequest("Cart is empty");
        }

        var order = new Order
        {
            Id = Guid.NewGuid().ToString(),
            TenantId = cart.TenantId,
            MarketId = cart.MarketId,
            OrderNumber = $"ORD-{DateTime.UtcNow:yyyyMMdd}-{Random.Shared.Next(1000, 9999)}",
            Status = "pending",
            CreatedAt = DateTime.UtcNow
        };
        var unavailable = UnavailableItemsError(cart);
        if (unavailable != null)
        {
            return BadRequest(unavailable);
        }

        ApplyCartAndPricing(order, request, cart, _store.GetMarket(cart.MarketId));

        _store.AddOrder(order);

        // DON'T clear cart here - payment might fail due to stock validation
        // Cart will be cleared when order is successfully paid
        return Ok(order);
    }

    /// <summary>
    /// Rebuilds an existing unpaid order from the session's current cart plus fresh customer/address/
    /// custom-property data, keeping its Id, OrderNumber and CreatedAt. Exists so a storefront that
    /// re-submits checkout (customer backed out at the payment provider) updates the order it already
    /// created instead of minting a second one.
    /// </summary>
    [Authorize]
    [HttpPut("{id}")]
    public ActionResult<Order> UpdateOrder(string id, [FromBody] CreateOrderRequest request)
    {
        var order = FindOrder(id);
        if (order == null)
        {
            return NotFound();
        }

        var market = _store.GetMarket(order.MarketId);

        // Never rewrite the totals of an order that is paid, shipped, cancelled or refunded — that would
        // corrupt a real sale. Money already moved counts too, even if the status hasn't caught up yet.
        if (!OrderStatusService.IsUpdatable(order, market))
        {
            return Conflict($"Order '{id}' is no longer updatable (status '{order.Status}', payment '{order.PaymentStatus ?? "none"}')");
        }

        // Scope the cart to the ORDER's tenant/market, not the request headers, so an update can never
        // move an order between markets.
        var cart = _store.GetOrCreateCart(request.SessionId, order.TenantId, order.MarketId);
        if (cart.Items.Count == 0)
        {
            return BadRequest("Cart is empty");
        }

        // Deliberately not routed through OrderStatusService.ApplyStatus: that reserves/releases stock
        // on settle transitions, and an update is not a status change. Status, PaymentStatus,
        // PaymentReference and TrackingNumber are left exactly as they were.
        var unavailable = UnavailableItemsError(cart);
        if (unavailable != null)
        {
            return BadRequest(unavailable);
        }

        ApplyCartAndPricing(order, request, cart, market);
        _store.UpdateOrder(order); // stamps UpdatedAt

        return Ok(order);
    }

    /// <summary>
    /// The error for a cart holding a product that is no longer on sale, or null (F07). A line is checked when it is added,
    /// but a product can be drafted, deactivated or deleted after that, and the cart line is a snapshot that would still
    /// check out. Only an <b>active</b> product can be ordered; the shopper is told which lines to remove.
    /// </summary>
    private string? UnavailableItemsError(Cart cart)
    {
        var names = cart.Items
            .Where(i => _store.GetProduct(i.ProductId) is not { } product || !product.IsActive())
            .Select(i => i.ProductName)
            .Distinct()
            .ToList();

        return names.Count == 0
            ? null
            : $"No longer available: {string.Join(", ", names)}. Please remove them from your cart.";
    }

    /// <summary>
    /// Writes the cart's lines and the market's pricing (goods tax from the shipping country,
    /// shipping, payment surcharge + its tax, total) onto an order, along with the caller's customer
    /// details. Shared by POST and PUT so a re-submitted checkout re-prices exactly like a first one.
    /// Never touches Id / OrderNumber / Status / CreatedAt / Payment* / TrackingNumber.
    /// </summary>
    private void ApplyCartAndPricing(Order order, CreateOrderRequest request, Cart cart, Market? market)
    {
        var orderCurrency = market?.Currency ?? "USD";
        var shippingMethods = market?.Settings?.ShippingMethods ?? new List<ShippingMethod>();
        var shippingMethod = !string.IsNullOrEmpty(request.ShippingMethodId)
            ? shippingMethods.FirstOrDefault(m => m.Id == request.ShippingMethodId)
            : shippingMethods.FirstOrDefault();
        var shippingCost = shippingMethod?.Price ?? 0m;

        // Re-resolve goods tax here rather than inheriting cart.Tax: the cart had no address, so a
        // tax class with per-country rates could only offer its default until now.
        var goodsTaxRate = market?.Settings?.ResolveGoodsTaxRate(request.ShippingAddress.Country) ?? 0m;
        var tax = Math.Round(cart.Subtotal * goodsTaxRate, 2, MidpointRounding.AwayFromZero);

        PaymentSurcharge? surcharge = null;
        if (!string.IsNullOrEmpty(market?.Settings?.PaymentProvider))
            market.Settings.PaymentSurcharges?.TryGetValue(market.Settings.PaymentProvider, out surcharge);
        var paymentFee = surcharge?.Amount ?? 0m;
        var paymentFeeTaxRate = paymentFee > 0
            ? TaxClass.ResolveRate(market?.Settings?.TaxClasses, surcharge?.TaxClassId, request.ShippingAddress.Country)
            : 0m;
        var paymentFeeTax = Math.Round(paymentFee * paymentFeeTaxRate, 2, MidpointRounding.AwayFromZero);

        order.Customer = request.Customer;
        order.ShippingAddress = request.ShippingAddress;
        order.BillingAddress = request.BillingAddress;
        order.Items = cart.Items.Select(ci =>
        {
            var product = _store.GetProducts().FirstOrDefault(p => p.Id == ci.ProductId && p.IsCurrentVersion);
            string sku = "";
            if (!string.IsNullOrEmpty(ci.VariantId))
            {
                var variant = product?.Variants?.FirstOrDefault(v => v.Id == ci.VariantId);
                sku = variant?.Sku ?? "";
            }
            else
            {
                sku = product?.Sku ?? "";
            }

            return new OrderItem
            {
                Id = Guid.NewGuid().ToString(),
                ProductId = ci.ProductId,
                VariantId = ci.VariantId,  // CRITICAL: Include VariantId
                ItemType = ci.ItemType,
                ItemSubType = ci.ItemSubType,
                ProductName = ci.ProductName,
                Sku = sku,
                ProductImageUrl = ci.ProductImageUrl,
                UnitPrice = ci.UnitPrice,
                Quantity = ci.Quantity,
                Subtotal = ci.Subtotal,
                Currency = orderCurrency
            };
        }).ToList();
        order.Subtotal = cart.Subtotal;
        order.Tax = tax;
        order.ShippingCost = shippingCost;
        order.PaymentFee = paymentFee;
        order.PaymentFeeTax = paymentFeeTax;
        order.Total = cart.Subtotal + tax + shippingCost + paymentFee + paymentFeeTax;
        order.CustomProperties = request.CustomProperties;
        order.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// An order carries the buyer's name, email and addresses, so it is only ever shown to the
    /// tenant it belongs to. Another tenant's order answers 404 — the same as one that doesn't
    /// exist — so the response can't be used to probe for ids.
    /// </summary>
    [Authorize]
    [HttpGet("{id}")]
    public ActionResult<Order> GetOrder(string id)
    {
        var order = FindOrder(id);
        if (order == null)
        {
            return NotFound();
        }
        return Ok(order);
    }

    [Authorize]
    [HttpPut("{id}/status")]
    public ActionResult<Order> UpdateOrderStatus(
        string id,
        [FromBody] UpdateOrderStatusRequest request)
    {
        var order = FindOrder(id);
        if (order == null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(request.Status))
        {
            return BadRequest("Status is required");
        }

        // The lifecycle rules (D05) and the store's own status list come first; stock validation,
        // tracking number and stock reserve/release live in OrderStatusService so the payment
        // webhook gets exactly the same behaviour.
        var market = _store.GetMarket(order.MarketId);
        var unknown = OrderStatusService.CheckKnownToStore(
            request.Status, market, _store.GetOrderStatusCodes(order.TenantId, order.MarketId));
        if (unknown != null)
        {
            return BadRequest(unknown);
        }

        var refused = OrderStatusService.CheckTransition(order, request.Status, market);
        if (refused != null)
        {
            return Conflict(refused);
        }

        var error = OrderStatusService.ApplyStatus(order, request.Status, market);
        if (error != null)
        {
            return BadRequest(error);
        }

        _store.UpdateOrder(order);
        return Ok(order);
    }
}
