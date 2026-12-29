using Freestore.Data;
using Freestore.Data.Entities;

namespace Freestore.Api.Services;

/// <summary>
/// What a category's parent and a product's categories may point at (F04).
/// <para>
/// Both references come straight from the request body, and a catalog belongs to one store of one tenant, so a
/// reference is only valid when it names a category <b>in the same tenant and the same store</b>. Without that a
/// caller could attach its rows to another tenant's category (which then could not be deleted: "has subcategories",
/// "has products", which also tells the caller the category exists), and a category could be made its own ancestor,
/// which sends <c>GET /products?categoryId=</c> into endless recursion and takes the whole API down.
/// </para>
/// <para>
/// A category that does not exist, belongs to another tenant, or belongs to another store of the same tenant gets the
/// <b>same</b> answer, so the reply cannot be used to find out which ids exist elsewhere.
/// </para>
/// <para>
/// Only references being <em>added</em> are checked. A row saved before this check can already hold a bad one, and
/// the admin screens only list valid categories, so the user could never remove it: re-saving a row must not fail
/// over something it already had and cannot see. A bad reference stays as it was, and no new one can be made.
/// </para>
/// </summary>
public static class CatalogReferences
{
    public const string ParentNotFound = "Parent category not found";
    public const string ParentLoop = "That parent would make the category its own ancestor";

    /// <summary>
    /// The error for a category's <c>ParentId</c>, or null when it is fine. <paramref name="category"/> already carries
    /// its final tenant and store; <paramref name="currentParentId"/> is what the stored category has now (null on create).
    /// </summary>
    public static string? ValidateParent(DataStore store, Category category, string? currentParentId)
    {
        var parentId = category.ParentId;
        if (string.IsNullOrEmpty(parentId)) return null;
        if (string.Equals(parentId, currentParentId, StringComparison.Ordinal)) return null;

        var parent = store.GetCategory(parentId);
        if (parent == null || parent.TenantId != category.TenantId || parent.MarketId != category.MarketId)
            return ParentNotFound;

        // Walk up from the proposed parent. Reaching the category itself, or any category twice, is a loop.
        var seen = new HashSet<string>(StringComparer.Ordinal) { category.Id };
        for (var current = parent; current != null;
             current = string.IsNullOrEmpty(current.ParentId) ? null : store.GetCategory(current.ParentId))
        {
            if (!seen.Add(current.Id)) return ParentLoop;
        }

        return null;
    }

    /// <summary>
    /// Splits a product's <c>CategoryIds</c> into the ones that may stay and the ones that may not.
    /// <paramref name="product"/> already carries its final tenant and store; <paramref name="currentCategoryIds"/> is what
    /// the stored product has now (null on create): a reference already there is kept, whatever it points at.
    /// </summary>
    public static (List<string> Kept, List<string> Rejected) SplitProductCategories(
        DataStore store, Product product, IEnumerable<string>? currentCategoryIds)
    {
        var current = currentCategoryIds?.ToHashSet(StringComparer.Ordinal) ?? [];
        var kept = new List<string>();
        var rejected = new List<string>();

        foreach (var id in product.CategoryIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
        {
            var category = current.Contains(id) ? null : store.GetCategory(id);
            var fine = current.Contains(id)
                || (category != null && category.TenantId == product.TenantId && category.MarketId == product.MarketId);

            (fine ? kept : rejected).Add(id);
        }

        return (kept, rejected);
    }

    /// <summary>
    /// The error for a product's <c>CategoryIds</c> on create or update, or null when they are fine: the first one that
    /// may not be added. A missing, foreign and other-store category are answered the same way.
    /// </summary>
    public static string? ValidateProductCategories(DataStore store, Product product, IEnumerable<string>? currentCategoryIds)
    {
        var (_, rejected) = SplitProductCategories(store, product, currentCategoryIds);
        return rejected.Count == 0 ? null : $"Category not found: {rejected[0]}";
    }

    /// <summary>
    /// The categories an old version may bring back when it is restored, or null when all of them may stay (nothing to
    /// change). Restoring flips the old row back to current, so whatever that row names becomes live again: a category
    /// deleted since (the delete check only looks at current versions) would leave the product pointing at nothing, and
    /// a version saved before references were checked could name another tenant's category. There is no body to fix and
    /// refusing would strand the restore, so those are left out (the note on the version says which) and the rest comes back.
    /// </summary>
    public static (List<string>? Kept, List<string> Dropped) CategoriesForRestore(
        DataStore store, Product oldVersion, IEnumerable<string>? currentCategoryIds)
    {
        var (kept, rejected) = SplitProductCategories(store, oldVersion, currentCategoryIds);
        return rejected.Count == 0 ? (null, rejected) : (kept, rejected);
    }
}
