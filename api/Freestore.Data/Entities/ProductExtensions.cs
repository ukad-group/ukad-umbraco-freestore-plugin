namespace Freestore.Data.Entities;

public static class ProductExtensions
{
    /// <summary>
    /// Whether the product is on sale: only an <c>active</c> one is. A draft, inactive or deleted product is what the
    /// backoffice manages, so it cannot be put in a cart or ordered, even by someone who knows its id (F07).
    /// </summary>
    public static bool IsActive(this Product product)
        => string.Equals(product.Status, "active", StringComparison.OrdinalIgnoreCase);
}
