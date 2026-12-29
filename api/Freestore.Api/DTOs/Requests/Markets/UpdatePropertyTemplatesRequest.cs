using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdatePropertyTemplatesRequest
{
    public List<CustomPropertyTemplate> Templates { get; set; } = new();
}
