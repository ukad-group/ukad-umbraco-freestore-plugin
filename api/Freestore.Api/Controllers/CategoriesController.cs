using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Freestore.Api.Authentication;
using Freestore.Api.Services;
using Freestore.Data;
using Freestore.Data.Entities;

namespace Freestore.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/v1/[controller]")]
public class CategoriesController : ControllerBase
{
    private readonly DataStore _store = DataStore.Instance;

    /// <summary>
    /// The category, if it belongs to a tenant the caller may touch (else null → 404). The id in the URL
    /// used to be trusted as-is, so any key or login could reach any tenant's categories (F04).
    /// </summary>
    private Category? FindCategory(string id)
        => _store.GetCategory(id).OnlyIfAccessibleBy(User, c => c.TenantId);

    [HttpGet]
    public ActionResult<List<Category>> GetCategories(
        [FromQuery] string? tenantId = null,
        [FromQuery] string? marketId = null,
        [FromHeader(Name = "X-Tenant-ID")] string? headerTenantId = null,
        [FromHeader(Name = "X-Market-ID")] string? headerMarketId = null)
    {
        var categories = _store.GetCategories().AsQueryable();

        // The tenant comes from the credential, not just from what the client sent: the request used to
        // be the only filter, so leaving it off listed every tenant's categories.
        if (!TenantAccess.TryResolveTenant(User, tenantId ?? headerTenantId, out var effectiveTenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // Use header values if query params not provided
        var effectiveMarketId = marketId ?? headerMarketId;

        // Filter by tenant
        if (!string.IsNullOrEmpty(effectiveTenantId))
        {
            categories = categories.Where(c => c.TenantId == effectiveTenantId);
        }

        // Filter by market
        if (!string.IsNullOrEmpty(effectiveMarketId))
        {
            categories = categories.Where(c => c.MarketId == effectiveMarketId);
        }

        var categoriesList = categories.ToList();

        // Calculate product count for each category
        var allProducts = _store.GetProducts();
        foreach (var category in categoriesList)
        {
            category.ProductCount = allProducts.Count(p => p.CategoryIds.Contains(category.Id));
        }

        return Ok(categoriesList);
    }

    [HttpGet("{id}")]
    public ActionResult<Category> GetCategory(string id)
    {
        var category = FindCategory(id);
        if (category == null)
        {
            return NotFound();
        }

        // Calculate product count for this category
        var allProducts = _store.GetProducts();
        category.ProductCount = allProducts.Count(p => p.CategoryIds.Contains(category.Id));

        return Ok(category);
    }

    [HttpPost]
    public ActionResult<Category> CreateCategory(
        [FromBody] Category category,
        [FromHeader(Name = "X-Tenant-ID")] string? headerTenantId = null,
        [FromHeader(Name = "X-Market-ID")] string? headerMarketId = null)
    {
        // Generate ID if not provided
        if (string.IsNullOrEmpty(category.Id))
        {
            category.Id = $"cat-{Guid.NewGuid().ToString().Substring(0, 8)}";
        }

        // Set tenant and market from headers if not provided in body
        if (string.IsNullOrEmpty(category.TenantId) && !string.IsNullOrEmpty(headerTenantId))
        {
            category.TenantId = headerTenantId;
        }

        if (string.IsNullOrEmpty(category.MarketId) && !string.IsNullOrEmpty(headerMarketId))
        {
            category.MarketId = headerMarketId;
        }

        // Validate required fields
        if (string.IsNullOrEmpty(category.TenantId) || string.IsNullOrEmpty(category.MarketId))
        {
            return BadRequest(new { message = "TenantId and MarketId are required" });
        }

        // The tenant is whatever the body or header said, so it is checked against the caller — and so is
        // the store: a store of someone else's would put the row into their catalog.
        var market = _store.GetMarket(category.MarketId);
        if (!TenantAccess.CanAccess(User, category.TenantId)
            || (market != null && !TenantAccess.CanAccess(User, market.TenantId)))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // The parent comes from the body: it has to be a category of this tenant and store, and no loop.
        var parentError = CatalogReferences.ValidateParent(_store, category, currentParentId: null);
        if (parentError != null)
        {
            return BadRequest(new { message = parentError });
        }

        _store.AddCategory(category);
        return CreatedAtAction(nameof(GetCategory), new { id = category.Id }, category);
    }

    [HttpPut("{id}")]
    public ActionResult<Category> UpdateCategory(
        string id,
        [FromBody] Category category)
    {
        var existingCategory = FindCategory(id);
        if (existingCategory == null)
        {
            return NotFound();
        }

        // Ensure ID matches
        category.Id = id;

        // Preserve original tenant/market/created date
        category.TenantId = existingCategory.TenantId;
        category.MarketId = existingCategory.MarketId;
        category.CreatedAt = existingCategory.CreatedAt;

        // A parent being set or changed has to be a category of this tenant and store, and no loop.
        var parentError = CatalogReferences.ValidateParent(_store, category, existingCategory.ParentId);
        if (parentError != null)
        {
            return BadRequest(new { message = parentError });
        }

        _store.UpdateCategory(category);
        return Ok(category);
    }

    [HttpDelete("{id}")]
    public ActionResult DeleteCategory(string id)
    {
        var category = FindCategory(id);
        if (category == null)
        {
            return NotFound();
        }

        // Check if any categories have this as parent
        var childCategories = _store.GetCategories().Where(c => c.ParentId == id).ToList();
        if (childCategories.Any())
        {
            return BadRequest(new { message = "Cannot delete category with subcategories. Delete subcategories first." });
        }

        // Check if any products are in this category
        var productsInCategory = _store.GetProducts().Where(p => p.CategoryIds.Contains(id)).ToList();
        if (productsInCategory.Any())
        {
            return BadRequest(new { message = $"Cannot delete category. {productsInCategory.Count} product(s) are assigned to this category." });
        }

        _store.DeleteCategory(id);
        return NoContent();
    }
}
