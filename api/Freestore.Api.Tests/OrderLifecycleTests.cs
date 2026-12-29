using Freestore.Api.Controllers;
using Freestore.Api.DTOs.Requests.Orders;
using Freestore.Api.Services;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Data.ValueObjects.Order;
using Freestore.Data.ValueObjects.Tenant;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// D05: payment only moves forward. A paid order never goes back to an unpaid status, a cancelled or
/// refunded one is final, an unpaid one cannot be shipped or refunded, and stock follows the
/// lifecycle instead of the literal word "paid". Driven through the controllers, because the 409 and
/// the untouched order are what a client sees.
/// </summary>
[Collection("DataStore")]
public class OrderLifecycleTests
{
    // ── what must be refused ─────────────────────────────────────────────────

    [Theory]
    [InlineData("cancelled", "paid")]       // the old double-decrement: cancel returned stock, paid took it again
    [InlineData("cancelled", "processing")]
    [InlineData("refunded", "paid")]
    [InlineData("refunded", "cancelled")]
    [InlineData("paid", "pending")]         // never back to unpaid
    [InlineData("paid", "new")]
    [InlineData("processing", "on-hold")]
    [InlineData("shipped", "paid")]
    [InlineData("shipped", "processing")]
    [InlineData("shipped", "cancelled")]    // refund it instead
    [InlineData("completed", "shipped")]
    [InlineData("completed", "cancelled")]
    [InlineData("new", "shipped")]          // pay first
    [InlineData("new", "completed")]
    [InlineData("new", "refunded")]
    public void Transition_AgainstTheLifecycle_Is409_AndChangesNothing(string from, string to)
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed(status: from);
        var stockBefore = Stock();

        var result = Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = to });

        Assert.IsType<ConflictObjectResult>(result.Result);
        var after = DataStore.Instance.GetOrder(order.Id)!;
        Assert.Equal(from, after.Status);
        Assert.Equal(stockBefore, Stock());
    }

    [Fact]
    public void BackOffice_FollowsTheSameRules()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed(status: "cancelled");

        var result = new AdminOrdersController().AsSuperAdmin()
            .UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "paid" });

        Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal("cancelled", DataStore.Instance.GetOrder(order.Id)!.Status);
    }

    /// <summary>A payment the gateway captured makes the order paid even if its label lagged behind.</summary>
    [Fact]
    public void CapturedPayment_MakesTheOrderPaid_EvenWhileTheStatusSaysPending()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed(status: "pending", paymentStatus: "Captured");

        var result = Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "new" });

        Assert.IsType<ConflictObjectResult>(result.Result);
    }

    // ── what must keep working ───────────────────────────────────────────────

    [Fact]
    public void TheHappyPath_RunsEndToEnd_AndStockMovesOnce()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        var controller = Storefront();

        foreach (var status in new[] { "paid", "processing", "shipped", "completed", "refunded" })
        {
            var result = controller.UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = status });
            Assert.IsType<OkObjectResult>(result.Result);
            Assert.Equal(7, Stock());               // taken once at "paid"; a refund does not give it back
        }
        Assert.Equal("refunded", DataStore.Instance.GetOrder(order.Id)!.Status);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("pending")]
    [InlineData("on-hold")]
    public void AnUnpaidOrder_CanBeCancelledOrHeld_WithoutTouchingStock(string from)
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed(status: from);

        Assert.IsType<OkObjectResult>(Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "cancelled" }).Result);
        Assert.Equal(10, Stock());
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("processing")]
    public void CancellingAPaidOrder_GivesTheStockBack(string status)
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        var controller = Storefront();

        controller.UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = status });
        Assert.Equal(7, Stock());

        Assert.IsType<OkObjectResult>(controller.UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "cancelled" }).Result);
        Assert.Equal(10, Stock());
    }

    /// <summary>Processing means paid: reaching it from an unpaid status reserves stock, and moving on
    /// to paid does not reserve it a second time.</summary>
    [Fact]
    public void Processing_ReservesStockOnce()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        var controller = Storefront();

        controller.UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "processing" });
        controller.UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "paid" });

        Assert.Equal(7, Stock());
    }

    [Fact]
    public void ReassertingTheCurrentStatus_IsANoOp()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed(status: "cancelled");

        var result = Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "cancelled" });

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(10, Stock());
    }

    // ── PUT /orders/{id} ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("new", true)]
    [InlineData("pending", true)]
    [InlineData("paid", false)]
    [InlineData("processing", false)]
    [InlineData("shipped", false)]
    [InlineData("cancelled", false)]
    [InlineData("refunded", false)]
    public void OnlyAnUnpaidOrder_CanBeRebuiltFromTheCart(string status, bool updatable)
        => Assert.Equal(updatable, OrderStatusService.IsUpdatable(new Order { Status = status }, null));

    [Fact]
    public void AnOrderWithMoneyTaken_IsNotUpdatable_WhateverItsLabel()
        => Assert.False(OrderStatusService.IsUpdatable(new Order { Status = "pending", PaymentStatus = "Authorized" }, null));

    // ── the store's own status list ──────────────────────────────────────────

    [Fact]
    public void AStatusTheStoreNeverDefined_Is400()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        AddStoreStatuses("new", "paid", "cancelled");

        var result = Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "teleported" });

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("new", DataStore.Instance.GetOrder(order.Id)!.Status);
    }

    /// <summary>Checkout writes "paid" whether or not the operator kept a status by that name.</summary>
    [Fact]
    public void Paid_IsAlwaysAccepted_EvenWhenTheStoreDeletedIt()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        AddStoreStatuses("new", "cancelled");

        Assert.IsType<OkObjectResult>(Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "paid" }).Result);
    }

    [Fact]
    public void AStoreWithNoStatusesDefined_AcceptsAnyCode()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();

        Assert.IsType<OkObjectResult>(Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "awaiting-pickup" }).Result);
    }

    [Fact]
    public void AStatusTheStoreDefined_IsAccepted()
    {
        using var connection = InitializeInMemoryDataStore();
        var order = Seed();
        AddStoreStatuses("new", "paid", "shipped");

        Assert.IsType<OkObjectResult>(Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "paid" }).Result);
        Assert.IsType<OkObjectResult>(Storefront().UpdateOrderStatus(order.Id, new UpdateOrderStatusRequest { Status = "shipped" }).Result);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    // The collection runs one test at a time, so a static is safe.
    private static DbContextOptions<FreestoreDbContext>? _options;

    private static OrdersController Storefront() => new OrdersController().AsSuperAdmin();

    private static int? Stock()
        => DataStore.Instance.GetProducts().First(p => p.Id == "p1" && p.IsCurrentVersion).StockQuantity;

    private static void AddStoreStatuses(params string[] codes)
    {
        using var context = new FreestoreDbContext(_options!);
        foreach (var code in codes)
        {
            context.OrderStatuses.Add(new OrderStatus
            {
                Id = $"status-market-1-{code}", TenantId = "tenant-a", MarketId = "market-1",
                Name = code, Code = code, IsActive = true, CreatedAt = DateTime.UtcNow
            });
        }
        context.SaveChanges();
    }

    private static Order Seed(string status = "new", string? paymentStatus = null)
    {
        DataStore.Instance.AddMarket(new Market
        {
            Id = "market-1", TenantId = "tenant-a", Name = "Market 1", Currency = "USD",
            Settings = new MarketSettings()
        });
        DataStore.Instance.AddProduct(new Product
        {
            Id = "p1", TenantId = "tenant-a", MarketId = "market-1", Name = "Widget", Sku = "sku-1",
            StockQuantity = 10, Version = 1, IsCurrentVersion = true
        });

        var order = new Order
        {
            Id = Guid.NewGuid().ToString(),
            TenantId = "tenant-a",
            MarketId = "market-1",
            OrderNumber = "ORD-LIFE",
            Status = status,
            PaymentStatus = paymentStatus,
            Items = [new OrderItem { ProductId = "p1", Sku = "sku-1", ProductName = "Widget", Quantity = 3, UnitPrice = 10m, Subtotal = 30m }],
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        DataStore.Instance.AddOrder(order);

        // An order seeded straight into a settled phase has already taken its stock, as it would have
        // by going through the endpoint; otherwise "give it back" tests would start from the wrong place.
        if (OrderStatusService.PhaseOf(status, null) is OrderStatusService.OrderPhase.Paid or OrderStatusService.OrderPhase.Fulfilled
            or OrderStatusService.OrderPhase.Refunded)
        {
            DataStore.Instance.UpdateProductStock("p1", 7);
        }
        return order;
    }

    private static SqliteConnection InitializeInMemoryDataStore()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite(connection).Options;
        using (var context = new FreestoreDbContext(options))
        {
            context.Database.EnsureCreated();
        }
        _options = options;
        DataStore.Instance.InitializeDatabase(options);
        return connection; // keep alive — closing it drops the in-memory db
    }
}
