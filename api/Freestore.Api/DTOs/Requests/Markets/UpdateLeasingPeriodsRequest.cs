using Freestore.Data.ValueObjects.Tenant;

namespace Freestore.Api.DTOs.Requests.Markets;

public class UpdateLeasingPeriodsRequest
{
    public List<LeasingPeriod> Periods { get; set; } = new();
}
