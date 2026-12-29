using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateAttributesRequest
{
    public List<ProductAttribute> Attributes { get; set; } = new();
}
