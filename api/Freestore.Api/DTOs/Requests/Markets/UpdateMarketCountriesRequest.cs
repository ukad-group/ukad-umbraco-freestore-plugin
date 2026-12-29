using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateMarketCountriesRequest
{
    public List<MarketCountry> Countries { get; set; } = new();
}
