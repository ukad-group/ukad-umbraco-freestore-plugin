using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateShippingMethodsRequest
{
    public List<ShippingMethod> Methods { get; set; } = new();
}
