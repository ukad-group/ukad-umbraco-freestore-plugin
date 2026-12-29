using Freestore.Data.Entities;

namespace Freestore.Api.DTOs.Responses.Categories;

public class CategoryListResponse
{
    public List<Category> Data { get; set; } = new();
}
