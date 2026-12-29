using Freestore.Showcase.Models.DTOs;

namespace Freestore.Showcase.Models.ViewModels;

public class ProductDetailViewModel
{
    public ProductDto Product { get; set; } = new();
    public CategoryDto? Category { get; set; }
    public string CurrencySymbol { get; set; } = "$";
    public bool IsInStock => Product.StockQuantity > 0;
}
