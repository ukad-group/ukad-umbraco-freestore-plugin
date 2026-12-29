using Freestore.Api.Authentication;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Freestore.Api.Controllers;

/// <summary>
/// Discount codes of a store. The caller must authenticate (a backoffice login or an API key, as for
/// products) and may only touch their own tenant's: the API used to take no credential and trust
/// <c>X-Tenant-ID</c> / <c>X-Market-ID</c> as sent, so anyone could list, rewrite or delete any tenant's codes
/// (F44, F04).
/// </summary>
[Authorize]
[ApiController]
[Route("api/v1/discounts")]
public class DiscountsController : ControllerBase
{
    // Like every other controller: DataStore is a process-wide singleton with a private constructor and
    // is never registered with DI, so asking DI for one made every request to this controller a 500.
    private readonly DataStore _store = DataStore.Instance;

    private string TenantHeader => Request.Headers["X-Tenant-ID"].FirstOrDefault() ?? string.Empty;
    private string MarketHeader => Request.Headers["X-Market-ID"].FirstOrDefault() ?? string.Empty;

    /// <summary>The discount, if it belongs to a tenant the caller may touch (else null → 404).</summary>
    private Discount? FindDiscount(string id)
        => _store.GetDiscount(id).OnlyIfAccessibleBy(User, d => d.TenantId);

    [HttpGet]
    public IActionResult GetDiscounts()
    {
        // The tenant comes from the credential, not just from the header: naming another tenant is refused,
        // and leaving it off means the caller's own.
        if (!TenantAccess.TryResolveTenant(User, TenantHeader, out var tenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        return Ok(_store.GetDiscounts(tenantId ?? string.Empty, MarketHeader));
    }

    [HttpGet("{id}")]
    public IActionResult GetDiscount(string id)
    {
        var discount = FindDiscount(id);
        return discount == null ? NotFound() : Ok(discount);
    }

    [HttpPost]
    public IActionResult CreateDiscount([FromBody] Discount discount)
    {
        if (!TenantAccess.TryResolveTenant(User, TenantHeader, out var tenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // A store of someone else's would put the code into their shop.
        var marketId = MarketHeader;
        var market = _store.GetMarket(marketId);
        if (market != null && !TenantAccess.CanAccess(User, market.TenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        discount.TenantId = tenantId ?? string.Empty;
        discount.MarketId = marketId;
        var created = _store.AddDiscount(discount);
        return StatusCode(201, created);
    }

    [HttpPut("{id}")]
    public IActionResult UpdateDiscount(string id, [FromBody] Discount discount)
    {
        var existing = FindDiscount(id);
        if (existing == null) return NotFound();

        // An update edits a discount, it does not move it: the store used to copy the whole body over the
        // stored row, tenant and store included.
        discount.Id = id;
        discount.TenantId = existing.TenantId;
        discount.MarketId = existing.MarketId;
        var updated = _store.UpdateDiscount(discount);
        return updated == null ? NotFound() : Ok(updated);
    }

    [HttpDelete("{id}")]
    public IActionResult DeleteDiscount(string id)
    {
        if (FindDiscount(id) == null) return NotFound();

        return _store.DeleteDiscount(id) ? NoContent() : NotFound();
    }
}
