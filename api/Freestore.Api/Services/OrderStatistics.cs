using Freestore.Data.Entities;

namespace Freestore.Api.Services;

/// <summary>
/// The numbers behind the backoffice Analytics view (<c>GET /api/v1/orders/stats</c>), worked out over every order
/// the caller may see rather than one page of them, so the figures don't depend on how many orders a store has.
/// </summary>
public static class OrderStatistics
{
    /// <summary>The one status that counts as revenue: an order is money in hand once it is completed.</summary>
    public const string RevenueStatus = "completed";

    /// <summary>Orders still waiting on the store. <c>processing</c> is one of them: it is not finished yet.</summary>
    public static readonly IReadOnlySet<string> PendingStatuses =
        new HashSet<string>(["pending", "processing", "new"], StringComparer.OrdinalIgnoreCase);

    public static OrderStatsResponse Compute(IEnumerable<Order> orders)
    {
        var byStatus = orders
            .GroupBy(o => o.Status, StringComparer.OrdinalIgnoreCase)
            .Select(g => new OrderStatusStats(
                g.Key,
                g.Count(),
                IsRevenue(g.Key) ? g.Sum(o => o.Total) : 0m))
            .OrderByDescending(s => s.Count)
            .ThenBy(s => s.Status, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var completedCount = byStatus.Where(s => IsRevenue(s.Status)).Sum(s => s.Count);
        var revenue = byStatus.Sum(s => s.Revenue);

        return new OrderStatsResponse(
            TotalCount: byStatus.Sum(s => s.Count),
            Revenue: revenue,
            CompletedCount: completedCount,
            AverageOrderValue: completedCount > 0 ? Math.Round(revenue / completedCount, 2) : 0m,
            PendingCount: byStatus.Where(s => PendingStatuses.Contains(s.Status)).Sum(s => s.Count),
            ByStatus: byStatus);
    }

    private static bool IsRevenue(string status) => string.Equals(status, RevenueStatus, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Revenue">Sum of <see cref="Order.Total"/> over completed orders only.</param>
/// <param name="AverageOrderValue">Revenue divided by the number of completed orders (0 when there are none).</param>
/// <param name="PendingCount">Orders in one of <see cref="OrderStatistics.PendingStatuses"/>.</param>
/// <param name="ByStatus">Every status the orders are in, most used first. Revenue is non-zero only for completed.</param>
public record OrderStatsResponse(
    int TotalCount,
    decimal Revenue,
    int CompletedCount,
    decimal AverageOrderValue,
    int PendingCount,
    List<OrderStatusStats> ByStatus);

public record OrderStatusStats(string Status, int Count, decimal Revenue);
