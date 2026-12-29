using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Freestore.Api.Authentication;
using Freestore.Api.Services;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Api.DTOs.Requests.Products;

namespace Freestore.Api.Controllers;

[Authorize] // Require authentication for all product endpoints
[ApiController]
[Route("api/v1/[controller]")]
public class ProductsController : ControllerBase
{
    private readonly DataStore _store = DataStore.Instance;

    /// <summary>
    /// The product's current version, if it belongs to a tenant the caller may touch (else null → 404).
    /// The id in the URL used to be trusted as-is, so any key or login could reach any tenant's catalog (F04).
    /// </summary>
    private Product? FindProduct(string id)
        => _store.GetProducts().FirstOrDefault(p => p.Id == id && p.IsCurrentVersion)
            .OnlyIfAccessibleBy(User, p => p.TenantId);

    /// <summary>
    /// Whether a product in the status it has may be shown for this request (F07). <paramref name="status"/> speaks the
    /// list's language: <c>all</c> (every status), or one status. Left out, an API key sees <b>active</b> products only
    /// (a key is what a storefront holds, and a draft, inactive or deleted product has no business on a public page) while
    /// a backoffice login sees all, as before. A product that fails this is answered like a missing one.
    /// </summary>
    private bool IsVisible(Product product, string? status)
    {
        var wanted = string.IsNullOrWhiteSpace(status)
            ? (User.HasClaim(AppClaims.AuthType, AppClaims.AuthTypeApiKey) ? "active" : "all")
            : status.Trim();

        return wanted.Equals("all", StringComparison.OrdinalIgnoreCase)
            || product.Status.Equals(wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the caller may touch a product, judged on any stored version: historical and soft-deleted
    /// versions stay reachable by id (restore, purge), and all of a product's versions share one tenant.
    /// No version at all answers false, like a foreign one.
    /// </summary>
    private bool MayTouchVersionsOf(string id)
        => _store.GetProductVersions(id).FirstOrDefault().OnlyIfAccessibleBy(User, p => p.TenantId) != null;

    [HttpGet]
    public IActionResult GetProducts(
        [FromQuery] string? status = null,
        [FromQuery] string? categoryId = null,
        [FromQuery] string? search = null,
        [FromQuery] string? tenantId = null,
        [FromQuery] string? marketId = null,
        [FromQuery] string? sort = null, // "newest" (created first) — anything else: by name
        [FromQuery] bool paged = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromHeader(Name = "X-Tenant-ID")] string? headerTenantId = null,
        [FromHeader(Name = "X-Market-ID")] string? headerMarketId = null)
    {
        // Only return current versions
        var products = _store.GetProducts().Where(p => p.IsCurrentVersion).AsQueryable();

        // The tenant comes from the credential, not just from what the client sent: the request used to
        // be the only filter, so leaving it off listed every tenant's catalog.
        if (!TenantAccess.TryResolveTenant(User, tenantId ?? headerTenantId, out var effectiveTenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        // Use header values if query params not provided
        var effectiveMarketId = marketId ?? headerMarketId;

        // Filter by tenant
        if (!string.IsNullOrEmpty(effectiveTenantId))
        {
            products = products.Where(p => p.TenantId == effectiveTenantId);
        }

        // Filter by market
        if (!string.IsNullOrEmpty(effectiveMarketId))
        {
            products = products.Where(p => p.MarketId == effectiveMarketId);
        }

        // Filter by status - default to "active" only if not specified
        if (string.IsNullOrEmpty(status))
        {
            // Default behavior: return only active products
            products = products.Where(p => p.Status.Equals("active", StringComparison.OrdinalIgnoreCase));
        }
        else if (status.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            // "all" means every status a store manages (active/inactive/draft) — a soft-deleted
            // product is gone, not a status you can pick, so it stays out of the list *and* out of
            // the counts derived from it (the dashboard's Total/Low Stock/Out of Stock tiles).
            // Ask for status=deleted explicitly to see them.
            products = products.Where(p => !p.Status.Equals("deleted", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            products = products.Where(p => p.Status.Equals(status, StringComparison.OrdinalIgnoreCase));
        }

        // Filter by category (check if product is in this category or any of its subcategories)
        if (!string.IsNullOrEmpty(categoryId))
        {
            var categoryIdsToInclude = _store.GetCategoryWithDescendants(categoryId);
            products = products.Where(p => p.CategoryIds.Any(cid => categoryIdsToInclude.Contains(cid)));
        }

        // Search by name or SKU
        if (!string.IsNullOrEmpty(search))
        {
            products = products.Where(p =>
                p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (p.Sku != null && p.Sku.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                (p.Description != null && p.Description.Contains(search, StringComparison.OrdinalIgnoreCase)));
        }

        // Ordering is server-side like the filters above it — sorting a page in hand would only
        // sort that page. `newest` is what the backoffice list asks for, so a product someone just
        // created is the first row rather than wherever its name happens to fall; storefronts and
        // the pickers keep the alphabetical default.
        var result = (sort?.Equals("newest", StringComparison.OrdinalIgnoreCase) == true
            ? products.OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Name)
            : products.OrderBy(p => p.Name)).ToList();

        // Opt-in server-side pagination envelope. Existing callers (which never send
        // paged=true) keep receiving a plain array — unchanged contract.
        if (paged)
        {
            if (page < 1) page = 1;
            if (pageSize < 1) pageSize = 20;
            var items = result.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return Ok(new { items, total = result.Count, page, pageSize });
        }

        return Ok(result);
    }

    /// <summary>
    /// A product by its URL slug (F08). The store is the scope: <c>marketId</c> (query or <c>X-Market-ID</c>) is
    /// required, because a slug is only unique within one. A missing slug, another tenant's store and a store the
    /// slug isn't in all answer the same 404. <c>categoryId</c>, when given, also requires the product to be in that
    /// category or one below it (what a <c>/{category}/{slug}</c> URL means). A deleted product has no slug to find.
    /// </summary>
    [HttpGet("by-slug/{slug}")]
    public ActionResult<Product> GetProductBySlug(
        string slug,
        [FromQuery] string? tenantId = null,
        [FromQuery] string? marketId = null,
        [FromQuery] string? categoryId = null,
        [FromQuery] string? status = null,
        [FromHeader(Name = "X-Tenant-ID")] string? headerTenantId = null,
        [FromHeader(Name = "X-Market-ID")] string? headerMarketId = null)
    {
        if (!TenantAccess.TryResolveTenant(User, tenantId ?? headerTenantId, out var effectiveTenantId))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var effectiveMarketId = marketId ?? headerMarketId;
        if (string.IsNullOrEmpty(effectiveMarketId))
        {
            return BadRequest(new { message = "marketId is required" });
        }

        // A superadmin names no tenant of their own: the store's tenant is the scope then.
        var market = _store.GetMarket(effectiveMarketId);
        var scopeTenantId = effectiveTenantId ?? market?.TenantId;
        if (string.IsNullOrEmpty(scopeTenantId))
        {
            return NotFound();
        }

        var product = _store.GetProductBySlug(scopeTenantId, effectiveMarketId, ProductSlugs.Normalize(slug))
            .OnlyIfAccessibleBy(User, p => p.TenantId);
        if (product == null || !IsVisible(product, status))
        {
            return NotFound();
        }

        if (!string.IsNullOrEmpty(categoryId)
            && !product.CategoryIds.Any(cid => _store.GetCategoryWithDescendants(categoryId).Contains(cid)))
        {
            return NotFound();
        }

        return Ok(product);
    }

    /// <summary>
    /// Normalizes a slug that came in a body and checks it is free in the product's store. Null when it is fine (or
    /// when there is none: a create then derives one from the name, an update keeps the current one). The product
    /// already carries its final tenant and store.
    /// </summary>
    private string? CheckSlug(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Slug))
        {
            product.Slug = null;
            return null;
        }

        var slug = ProductSlugs.Normalize(product.Slug);
        if (slug.Length == 0)
        {
            return "Slug must contain letters or digits";
        }

        product.Slug = slug;
        return _store.IsProductSlugTaken(product.TenantId, product.MarketId, slug, product.Id)
            ? $"Slug already in use: {slug}"
            : null;
    }

    [HttpGet("{id}")]
    public ActionResult<Product> GetProduct(string id, [FromQuery] string? status = null)
    {
        // Get current version only
        var product = FindProduct(id);
        if (product == null || !IsVisible(product, status))
        {
            return NotFound();
        }
        return Ok(product);
    }

    [HttpPost]
    public ActionResult<Product> CreateProduct(
        [FromBody] Product product,
        [FromHeader(Name = "X-Tenant-ID")] string? headerTenantId = null,
        [FromHeader(Name = "X-Market-ID")] string? headerMarketId = null,
        [FromHeader(Name = "X-User-ID")] string? userId = null)
    {
        // Generate ID if not provided
        if (string.IsNullOrEmpty(product.Id))
        {
            product.Id = $"prod-{Guid.NewGuid().ToString().Substring(0, 8)}";
        }

        // Set tenant and market from headers if not provided in body
        if (string.IsNullOrEmpty(product.TenantId) && !string.IsNullOrEmpty(headerTenantId))
        {
            product.TenantId = headerTenantId;
        }

        if (string.IsNullOrEmpty(product.MarketId) && !string.IsNullOrEmpty(headerMarketId))
        {
            product.MarketId = headerMarketId;
        }

        // Validate required fields
        if (string.IsNullOrEmpty(product.TenantId) || string.IsNullOrEmpty(product.MarketId))
        {
            return BadRequest(new { message = "TenantId and MarketId are required" });
        }

        // The tenant is whatever the body or header said, so it is checked against the caller — and so is
        // the store: a store of someone else's would put the row into their catalog.
        var market = _store.GetMarket(product.MarketId);
        if (!TenantAccess.CanAccess(User, product.TenantId)
            || (market != null && !TenantAccess.CanAccess(User, market.TenantId)))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.IsNullOrWhiteSpace(product.Name))
        {
            return BadRequest(new { message = "Name is required" });
        }

        // Simple products (no variants) must carry a price
        if (!product.HasVariants && !(product.Price > 0))
        {
            return BadRequest(new { message = "Price is required for products without variants" });
        }

        var variantError = ValidateVariants(product);
        if (variantError != null)
        {
            return BadRequest(new { message = variantError });
        }

        // The categories come from the body: each has to be a category of this tenant and store.
        var categoryError = CatalogReferences.ValidateProductCategories(_store, product, currentCategoryIds: null);
        if (categoryError != null)
        {
            return BadRequest(new { message = categoryError });
        }

        var slugError = CheckSlug(product);
        if (slugError != null)
        {
            return BadRequest(new { message = slugError });
        }

        // Always derive currency from the market (single currency per market)
        if (market != null)
            product.Currency = market.Currency;

        // The author is the caller's own identity, not whatever the body claims (see ActingUser)
        product.VersionCreatedBy = ActingUser.Resolve(User, userId, product.VersionCreatedBy);

        _store.AddProduct(product);
        return CreatedAtAction(nameof(GetProduct), new { id = product.Id }, product);
    }

    [HttpPut("{id}")]
    public ActionResult<Product> UpdateProduct(
        string id,
        [FromBody] Product product,
        [FromHeader(Name = "X-User-ID")] string? userId = null)
    {
        var existingProduct = FindProduct(id);
        if (existingProduct == null)
        {
            return NotFound();
        }

        // Ensure ID matches
        product.Id = id;

        var variantError = ValidateVariants(product);
        if (variantError != null)
        {
            return BadRequest(new { message = variantError });
        }

        // Preserve original tenant/market/created date and market-derived currency
        product.TenantId = existingProduct.TenantId;
        product.MarketId = existingProduct.MarketId;
        product.CreatedAt = existingProduct.CreatedAt;
        product.Currency = existingProduct.Currency; // currency is market-level, not editable per product

        // A category being added has to be one of this tenant and store (those it already has are left as they were).
        var categoryError = CatalogReferences.ValidateProductCategories(_store, product, existingProduct.CategoryIds);
        if (categoryError != null)
        {
            return BadRequest(new { message = categoryError });
        }

        // No slug in the body keeps the current one. A deleted product frees its slug, so it is only checked while live
        // (reactivating one whose slug was taken meanwhile is refused until a free slug is given).
        if (string.IsNullOrWhiteSpace(product.Slug)) product.Slug = existingProduct.Slug;
        var slugError = ProductSlugs.IsLive(product) ? CheckSlug(product) : null;
        if (slugError != null)
        {
            return BadRequest(new { message = slugError });
        }

        // Update product with versioning
        _store.UpdateProduct(product, ActingUser.Resolve(User, userId), product.ChangeNotes);

        // Return the newly created version
        var updatedProduct = _store.GetProducts().FirstOrDefault(p => p.Id == id && p.IsCurrentVersion);
        return Ok(updatedProduct);
    }

    [HttpDelete("{id}")]
    public ActionResult DeleteProduct(string id)
    {
        var product = _store.GetProduct(id).OnlyIfAccessibleBy(User, p => p.TenantId);
        if (product == null)
        {
            return NotFound();
        }

        _store.DeleteProduct(id);
        return NoContent();
    }

    // Hard-delete: permanently removes all versions of the product (admin action). Resolves by
    // any version so already soft-deleted products can still be purged.
    [HttpDelete("{id}/permanent")]
    public ActionResult HardDeleteProduct(string id)
    {
        if (!MayTouchVersionsOf(id))
        {
            return NotFound();
        }

        _store.HardDeleteProduct(id);
        return NoContent();
    }

    // Reject duplicate variants: same non-empty SKU, or same option-combination.
    private static string? ValidateVariants(Product product)
    {
        if (!product.HasVariants || product.Variants == null)
            return null;

        var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCombos = new HashSet<string>();

        foreach (var variant in product.Variants)
        {
            if (!string.IsNullOrWhiteSpace(variant.Sku) && !seenSkus.Add(variant.Sku.Trim()))
            {
                return $"Duplicate variant SKU '{variant.Sku}'. Each variant must have a unique SKU.";
            }

            // Order-independent key for the option combination, by stable alias/id (rename-proof).
            var combo = string.Join("|", variant.Options
                .Select(o => new
                {
                    Attr = (o.AttributeId ?? o.Alias ?? string.Empty).Trim().ToLowerInvariant(),
                    Val = (o.ValueAlias ?? string.Empty).Trim().ToLowerInvariant()
                })
                .OrderBy(o => o.Attr, StringComparer.OrdinalIgnoreCase)
                .Select(o => $"{o.Attr}={o.Val}"));
            if (!seenCombos.Add(combo))
            {
                return "Duplicate variant: two variants share the same option combination.";
            }
        }

        return null;
    }

    // Version history endpoints

    [HttpGet("{id}/versions")]
    public ActionResult<List<Product>> GetProductVersions(string id)
    {
        var versions = _store.GetProductVersions(id);
        if (versions == null || versions.FirstOrDefault().OnlyIfAccessibleBy(User, p => p.TenantId) == null)
        {
            return NotFound();
        }
        return Ok(versions);
    }

    [HttpGet("{id}/versions/{version}")]
    public ActionResult<Product> GetProductVersion(string id, int version)
    {
        var product = _store.GetProductVersion(id, version).OnlyIfAccessibleBy(User, p => p.TenantId);
        if (product == null)
        {
            return NotFound();
        }
        return Ok(product);
    }

    [HttpPost("{id}/versions/{version}/restore")]
    public ActionResult<Product> RestoreProductVersion(
        string id,
        int version,
        [FromHeader(Name = "X-User-ID")] string? userId = null)
    {
        // The store restores by id alone, so the caller's tenant is checked before it is asked to.
        if (!MayTouchVersionsOf(id))
        {
            return NotFound();
        }

        // The old version's categories come back with it, so they are checked like any other being added; the ones
        // that no longer resolve (deleted since, or never valid) are left out instead of stranding the restore.
        IReadOnlyList<string>? categoryIds = null;
        var oldVersion = _store.GetProductVersion(id, version);
        if (oldVersion != null)
        {
            categoryIds = CatalogReferences.CategoriesForRestore(_store, oldVersion, _store.GetProduct(id)?.CategoryIds).Kept;
        }

        var restoredProduct = _store.RestoreProductVersion(id, version, ActingUser.Resolve(User, userId), categoryIds);
        if (restoredProduct == null)
        {
            return NotFound();
        }
        return Ok(restoredProduct);
    }

    // Stock management endpoint (does not create versions)

    [HttpPatch("{id}/stock")]
    public ActionResult UpdateProductStock(
        string id,
        [FromBody] UpdateStockRequest request)
    {
        var product = FindProduct(id);
        if (product == null)
        {
            return NotFound();
        }

        _store.UpdateProductStock(id, request.StockQuantity);
        return NoContent();
    }
}
