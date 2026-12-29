using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Freestore.Api.Authentication;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Api.DTOs.Requests.Tenants;
using Freestore.Api.DTOs.Responses.Tenants;

namespace Freestore.Api.Controllers;

[Authorize(Policy = "AdminOnly")]
[ApiController]
[Route("api/v1/admin/[controller]")]
public class TenantsController : ControllerBase
{
    private readonly DataStore _store = DataStore.Instance;

    /// <summary>
    /// The tenant, if it is one the caller may touch (else null → 404). AdminOnly means "a signed-in
    /// backoffice user", so by itself it let any login read, edit or deactivate any tenant (F04).
    /// </summary>
    private Tenant? FindTenant(string id) => _store.GetTenant(id).OnlyIfAccessibleBy(User, t => t.Id);

    [HttpGet]
    public ActionResult<TenantsResponse> GetTenants(
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 10)
    {
        // A tenant admin sees their own tenant, not the platform: only a superadmin spans tenants.
        if (!TenantAccess.TryResolveTenant(User, null, out var ownTenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var tenants = _store.GetTenants().AsQueryable();

        if (ownTenantId != null)
        {
            tenants = tenants.Where(t => t.Id == ownTenantId);
        }

        // Filter by search term
        if (!string.IsNullOrEmpty(search))
        {
            tenants = tenants.Where(t =>
                t.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.ContactEmail.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        // Filter by status
        if (!string.IsNullOrEmpty(status) && status != "all")
        {
            tenants = tenants.Where(t => t.Status == status);
        }

        var total = tenants.Count();
        var pagedTenants = tenants
            .OrderBy(t => t.DisplayName)
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToList();

        return Ok(new TenantsResponse
        {
            Data = pagedTenants,
            Total = total,
            Page = page,
            Limit = limit
        });
    }

    [HttpGet("{id}")]
    public ActionResult<Tenant> GetTenant(string id)
    {
        var tenant = FindTenant(id);
        if (tenant == null)
        {
            return NotFound();
        }
        return Ok(tenant);
    }

    [HttpPost]
    public ActionResult<Tenant> CreateTenant([FromBody] Tenant tenant)
    {
        // The one action with no existing tenant to compare the caller against: a new tenant belongs to
        // nobody yet, so creating one is the superadmin's alone — otherwise any login could mint tenants.
        if (!TenantAccess.IsSuperAdmin(User))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.IsNullOrEmpty(tenant.Id))
        {
            tenant.Id = $"tenant-{Guid.NewGuid().ToString().Substring(0, 8)}";
        }

        if (string.IsNullOrEmpty(tenant.Name) || string.IsNullOrEmpty(tenant.DisplayName))
        {
            return BadRequest(new { message = "Name and DisplayName are required" });
        }

        _store.AddTenant(tenant);
        return CreatedAtAction(nameof(GetTenant), new { id = tenant.Id }, tenant);
    }

    [HttpPut("{id}")]
    public ActionResult<Tenant> UpdateTenant(string id, [FromBody] UpdateTenantRequest request)
    {
        var tenant = FindTenant(id);
        if (tenant == null)
        {
            return NotFound();
        }

        // Update tenant properties
        if (!string.IsNullOrEmpty(request.DisplayName))
        {
            tenant.DisplayName = request.DisplayName;
        }

        if (!string.IsNullOrEmpty(request.ContactEmail))
        {
            tenant.ContactEmail = request.ContactEmail;
        }

        if (request.ContactPhone != null)
        {
            tenant.ContactPhone = request.ContactPhone;
        }

        tenant.UpdatedAt = DateTime.UtcNow;

        _store.UpdateTenant(tenant);

        return Ok(tenant);
    }

    [HttpDelete("{id}")]
    public IActionResult DeactivateTenant(string id)
    {
        var tenant = FindTenant(id);
        if (tenant == null)
        {
            return NotFound();
        }

        tenant.Status = "inactive";
        tenant.UpdatedAt = DateTime.UtcNow;
        _store.UpdateTenant(tenant);

        return NoContent();
    }

    [HttpPost("{id}/reactivate")]
    public ActionResult<Tenant> ReactivateTenant(string id)
    {
        var tenant = FindTenant(id);
        if (tenant == null)
        {
            return NotFound();
        }

        tenant.Status = "active";
        tenant.UpdatedAt = DateTime.UtcNow;
        _store.UpdateTenant(tenant);

        return Ok(tenant);
    }
}
