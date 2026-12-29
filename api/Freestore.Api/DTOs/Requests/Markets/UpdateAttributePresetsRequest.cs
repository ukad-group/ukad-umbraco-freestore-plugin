using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateAttributePresetsRequest
{
    public List<ProductAttributePreset> Presets { get; set; } = new();
}
