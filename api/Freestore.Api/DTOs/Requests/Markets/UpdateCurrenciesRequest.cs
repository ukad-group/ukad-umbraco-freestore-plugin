using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateCurrenciesRequest
{
    public List<Currency> Currencies { get; set; } = new();
}
