using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Api.Authentication;
using Freestore.Api.DTOs.Requests.Orders;
using Freestore.Api.Services;

namespace Freestore.Api.Controllers;

[Authorize(Policy = "AdminOnly")]
[ApiController]
[Route("api/v1/admin/orders")]
public class AdminOrdersController : ControllerBase
{
    private readonly DataStore _store = DataStore.Instance;

    /// <summary>The order, if it belongs to a tenant the caller may touch (else null → 404, like a missing one).</summary>
    private Order? FindOrder(string id) => _store.GetOrder(id).OnlyIfAccessibleBy(User, o => o.TenantId);

    [HttpGet]
    public ActionResult<List<Order>> GetOrders(
        [FromQuery] string? status = null,
        [FromQuery] string? tenantId = null,
        [FromQuery] string? marketId = null)
    {
        // AdminOnly means "a signed-in backoffice user", not "an administrator of every tenant": a
        // tenant admin is pinned to their own tenant, only a superadmin lists across them.
        if (!TenantAccess.TryResolveTenant(User, tenantId, out tenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var orders = _store.GetAllOrders();

        if (!string.IsNullOrEmpty(status))
        {
            orders = orders.Where(o => o.Status.Equals(status, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            orders = orders.Where(o => o.TenantId == tenantId).ToList();
        }

        if (!string.IsNullOrEmpty(marketId))
        {
            orders = orders.Where(o => o.MarketId == marketId).ToList();
        }

        return Ok(orders.OrderByDescending(o => o.CreatedAt).ToList());
    }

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

    /// <summary>
    /// Import a historical order verbatim (e.g. data migration). Writes the supplied
    /// Id, OrderNumber, Status, totals and timestamps as-is — no cart, no number/date
    /// generation, and no stock side-effects. Returns 409 if the Id already exists
    /// (use PUT to replace).
    /// </summary>
    [HttpPost]
    public ActionResult<Order> ImportOrder([FromBody] ImportOrderRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            return BadRequest(new { error = "Order Id is required for import" });
        }
        if (string.IsNullOrWhiteSpace(request.OrderNumber))
        {
            return BadRequest(new { error = "OrderNumber is required" });
        }
        if (!TenantAccess.CanAccess(User, request.TenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cannot import orders for another tenant" });
        }

        if (_store.GetOrder(request.Id) != null)
        {
            return Conflict(new { error = $"Order '{request.Id}' already exists" });
        }

        var order = MapToOrder(request);
        _store.AddOrder(order);
        return CreatedAtAction(nameof(GetOrder), new { id = order.Id }, order);
    }

    /// <summary>
    /// Upsert a historical order by Id — full replace, written verbatim. Makes
    /// re-running an import idempotent.
    /// </summary>
    [HttpPut("{id}")]
    public ActionResult<Order> UpsertOrder(string id, [FromBody] ImportOrderRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OrderNumber))
        {
            return BadRequest(new { error = "OrderNumber is required" });
        }

        if (!TenantAccess.CanAccess(User, request.TenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Cannot import orders for another tenant" });
        }

        // The replace below deletes whatever holds this id, so it must be the caller's own order:
        // without this a tenant admin could overwrite — or erase — another tenant's order by id.
        // Answered as "not found", like every other cross-tenant read.
        var existing = _store.GetOrder(id);
        if (existing != null && !TenantAccess.CanAccess(User, existing.TenantId))
        {
            return NotFound();
        }

        request.Id = id;
        var order = MapToOrder(request);

        // Delete-then-add so the order is stored verbatim (preserves CreatedAt AND
        // UpdatedAt; DataStore.UpdateOrder would stamp UpdatedAt = UtcNow).
        if (existing != null)
        {
            _store.DeleteOrder(id);
        }
        _store.AddOrder(order);
        return Ok(order);
    }

    private static Order MapToOrder(ImportOrderRequest r) => new()
    {
        Id = r.Id,
        TenantId = r.TenantId,
        MarketId = r.MarketId,
        OrderNumber = r.OrderNumber,
        Status = string.IsNullOrWhiteSpace(r.Status) ? "completed" : r.Status,
        Subtotal = r.Subtotal,
        Tax = r.Tax,
        ShippingCost = r.ShippingCost,
        Total = r.Total,
        Customer = r.Customer,
        ShippingAddress = r.ShippingAddress,
        BillingAddress = r.BillingAddress,
        Items = r.Items,
        TrackingNumber = r.TrackingNumber,
        CustomProperties = r.CustomProperties,
        PaymentStatus = r.PaymentStatus,
        PaymentReference = r.PaymentReference,
        CreatedAt = r.CreatedAt == default ? DateTime.UtcNow : r.CreatedAt,
        UpdatedAt = r.UpdatedAt != default ? r.UpdatedAt
                  : r.CreatedAt != default ? r.CreatedAt
                  : DateTime.UtcNow,
    };

    [HttpPut("{id}/status")]
    public ActionResult<Order> UpdateOrderStatus(string id, [FromBody] UpdateOrderStatusRequest request)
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

        // Same shared transition the storefront endpoint and the payment webhook use, so marking an
        // order paid from the backoffice reserves stock (and cancelling releases it) instead of
        // silently skipping both.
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

        order.UpdatedAt = DateTime.UtcNow;
        _store.UpdateOrder(order);

        return Ok(order);
    }
}
