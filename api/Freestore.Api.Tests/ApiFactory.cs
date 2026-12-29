using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Freestore.Api.Authentication;
using Freestore.Data;
using Freestore.Data.Entities;
using Freestore.Data.ValueObjects.Tenant;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Freestore.Api.Tests;

/// <summary>
/// Hosts the real API pipeline (authentication, authorization policies, routing, JSON) over a
/// throwaway SQLite file, so a test can see what a controller-level test cannot: the 401 an
/// anonymous caller gets and what actually ends up in a response body.
/// <para>
/// The startup seeds the database like any other run (tenants, markets, users). Tests add their own
/// API keys and orders on top. Never points at <c>freestore.db</c>: the host is checked before anything
/// is written, and refuses to continue if the connection string override didn't take.
/// </para>
/// DataStore.Instance is a process-wide singleton that this host re-initialises, so every class that
/// uses it belongs to the "DataStore" collection.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public const string KeyTenantA = "test-key-tenant-a";
    public const string KeyTenantB = "test-key-tenant-b";

    public const string TenantA = "tenant-a";
    public const string TenantB = "tenant-b";
    public const string MarketA = "market-1";
    public const string MarketB = "market-4";

    public string DbPath { get; } = Path.Combine(Path.GetTempPath(), $"freestore-api-tests-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={DbPath}";

    /// <summary>The <c>Secrets:MasterKey</c> the host starts with; none unless a derived factory sets one.</summary>
    protected virtual string? MasterKey => null;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);

        // A host that is not Development refuses the key appsettings.json ships (JwtSecretCheck), and several
        // test hosts run as Production. Tokens are minted from this same configuration value.
        builder.UseSetting("Jwt:SecretKey", "test-only-jwt-secret-key-0123456789-abcdefghij");

        // Rate limiting is on by default, and a test class makes far more requests from its one (unnamed)
        // client than a real caller would. The limiter has its own tests (RateLimitedApiFactory).
        builder.UseSetting("RateLimiting:Enabled", "false");

        if (MasterKey is not null) builder.UseSetting("Secrets:MasterKey", MasterKey);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);

        // Fail before writing a single row if this is not the throwaway database.
        using (var scope = host.Services.CreateScope())
        {
            var dataSource = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>()
                .Database.GetDbConnection().DataSource;
            if (!string.Equals(Path.GetFullPath(dataSource), DbPath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Test host is using '{dataSource}', not its own database '{DbPath}'. Refusing to seed it.");
            }
        }

        SeedKeys(host.Services);
        return host;
    }

    private static void SeedKeys(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.ApiKeys.Add(NewKey("test-key-a", TenantA, MarketA, KeyTenantA));
        db.ApiKeys.Add(NewKey("test-key-b", TenantB, MarketB, KeyTenantB));
        db.SaveChanges();
    }

    private static ApiKey NewKey(string id, string tenantId, string marketId, string rawKey) => new()
    {
        Id = id,
        TenantId = tenantId,
        MarketId = marketId,
        Name = $"Test key {id}",
        KeyHash = DataStore.HashApiKey(rawKey), // the SHA256 form keys created in the admin UI have
        LastFourChars = rawKey[^4..],
        Status = "active",
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>A fresh pending order (own id, own webhook secret) so no test depends on, or
    /// disturbs, another's.</summary>
    public Order AddOrder(string tenantId)
    {
        var id = $"f03-{Guid.NewGuid():N}";
        var order = new Order
        {
            Id = id,
            TenantId = tenantId,
            MarketId = tenantId == TenantA ? MarketA : MarketB,
            OrderNumber = $"ORD-{id[^6..]}",
            Status = "pending",
            PaymentReference = $"pay-{id}",
            PaymentWebhookSecret = SecretOf(id),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        order.Customer.FullName = "Test Buyer";
        order.Customer.Email = $"buyer-{id[^6..]}@example.com";

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Orders.Add(order);
        db.SaveChanges();
        return order;
    }

    public static string SecretOf(string orderId) => $"whsec-{orderId}";

    public const string MarketAttributeId = "attr-1";
    public const string MarketPresetId = "preset-1";

    /// <summary>The Nets Easy secret planted by <see cref="AddMarket"/>, so a test can look for it in a response.</summary>
    public static string PaymentSecretOf(string marketId) => $"sk-live-{marketId}";

    /// <summary>
    /// A fresh market with a payment secret, one attribute and one preset (so a by-id write on a
    /// foreign market cannot "pass" by failing to find the inner entity), owned by <paramref name="tenantId"/>.
    /// Each test gets its own, so a destructive call in one cannot disturb another.
    /// </summary>
    public Market AddMarket(string tenantId)
    {
        var id = $"f01-{Guid.NewGuid():N}";
        var market = new Market
        {
            Id = id,
            TenantId = tenantId,
            Name = "F01 test market",
            Code = $"F01-{id[^6..]}",
            Currency = "USD",
            Status = "active",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Settings = new MarketSettings
            {
                PaymentProviders = new Dictionary<string, JsonElement>
                {
                    ["nets-easy"] = JsonSerializer.SerializeToElement(new { liveSecretKey = PaymentSecretOf(id), testMode = true })
                },
                Attributes = [new ProductAttribute { Id = MarketAttributeId, Name = "Size", Alias = "size" }],
                AttributePresets = [new ProductAttributePreset { Id = MarketPresetId, Name = "Clothing", Alias = "clothing" }]
            }
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Markets.Add(market);
        db.SaveChanges();
        return market;
    }

    /// <summary>A fresh active key (own id, own secret) for a market — or a tenant-level one when
    /// <paramref name="marketId"/> is empty — so a revoke in one test cannot disturb another.</summary>
    public ApiKey AddApiKey(string tenantId, string marketId)
    {
        var id = $"f01-key-{Guid.NewGuid():N}";
        var key = NewKey(id, tenantId, marketId, $"raw-{id}");

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.ApiKeys.Add(key);
        db.SaveChanges();
        return key;
    }

    public string? ApiKeyStatus(string id)
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().ApiKeys.AsNoTracking().FirstOrDefault(k => k.Id == id)?.Status;
    }

    /// <summary>How many keys exist for a market ("" = the tenant-level ones of <paramref name="tenantId"/>).</summary>
    public int CountApiKeys(string tenantId, string marketId)
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().ApiKeys.AsNoTracking()
            .Count(k => k.TenantId == tenantId && k.MarketId == marketId);
    }

    /// <summary>The stored market as JSON — for "nothing about it changed" assertions.</summary>
    public string? SnapshotMarket(string id)
    {
        using var scope = Services.CreateScope();
        var market = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Markets.AsNoTracking().FirstOrDefault(m => m.Id == id);
        return market == null ? null : JsonSerializer.Serialize(market);
    }

    public List<Market> AllMarkets()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Markets.AsNoTracking().ToList();
    }

    // ── F04: catalog, statuses, discounts, tenants ───────────────────────────
    // Each helper adds a row with its own id, so a destructive call in one test cannot disturb another,
    // and a Snapshot* returns the stored row as JSON — for "a refused write changed nothing" assertions.

    /// <summary>The seeded store a tenant's keys belong to — where its catalog rows live.</summary>
    public static string MarketOf(string tenantId) => tenantId == TenantA ? MarketA : MarketB;

    public Product AddProduct(string tenantId)
    {
        var id = $"f04-prod-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        var product = new Product
        {
            Id = id,
            TenantId = tenantId,
            MarketId = MarketOf(tenantId),
            Name = "F04 product",
            Price = 10m,
            StockQuantity = 5,
            Status = "active",
            CreatedAt = now,
            UpdatedAt = now,
            VersionCreatedAt = now,
            VersionCreatedBy = "test"
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Products.Add(product);
        db.SaveChanges();
        return product;
    }

    /// <summary>Every stored version of a product — a refused restore or edit must leave this as it was.</summary>
    public string SnapshotProduct(string id)
    {
        using var scope = Services.CreateScope();
        var versions = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Products.AsNoTracking()
            .Where(p => p.Id == id).OrderBy(p => p.Version).ToList();
        return JsonSerializer.Serialize(versions);
    }

    public List<Product> AllProducts()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Products.AsNoTracking().ToList();
    }

    public Category AddCategory(string tenantId)
    {
        var id = $"f04-cat-{Guid.NewGuid():N}";
        var category = new Category
        {
            Id = id,
            TenantId = tenantId,
            MarketId = MarketOf(tenantId),
            Name = "F04 category",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Categories.Add(category);
        db.SaveChanges();
        return category;
    }

    public string? SnapshotCategory(string id)
    {
        using var scope = Services.CreateScope();
        var category = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Categories.AsNoTracking().FirstOrDefault(c => c.Id == id);
        return category == null ? null : JsonSerializer.Serialize(category);
    }

    public List<Category> AllCategories()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Categories.AsNoTracking().ToList();
    }

    /// <summary>A custom (deletable, non-default) status of the tenant's seeded store.</summary>
    public OrderStatus AddOrderStatus(string tenantId)
    {
        var id = $"f04-status-{Guid.NewGuid():N}";
        var status = new OrderStatus
        {
            Id = id,
            TenantId = tenantId,
            MarketId = MarketOf(tenantId),
            Name = "F04 status",
            Code = $"f04-{id[^8..]}",
            SortOrder = 99,
            IsSystemDefault = false,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.OrderStatuses.Add(status);
        db.SaveChanges();
        return status;
    }

    public string? SnapshotOrderStatus(string id)
    {
        using var scope = Services.CreateScope();
        var status = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().OrderStatuses.AsNoTracking().FirstOrDefault(s => s.Id == id);
        return status == null ? null : JsonSerializer.Serialize(status);
    }

    public List<OrderStatus> AllOrderStatuses()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().OrderStatuses.AsNoTracking().ToList();
    }

    public Discount AddDiscount(string tenantId)
    {
        var id = Guid.NewGuid().ToString();
        var discount = new Discount
        {
            Id = id,
            TenantId = tenantId,
            MarketId = MarketOf(tenantId),
            Code = $"F04-{id[..8]}",
            Name = "F04 discount",
            Type = "percentage",
            Value = 10m
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Discounts.Add(discount);
        db.SaveChanges();
        return discount;
    }

    public string? SnapshotDiscount(string id)
    {
        using var scope = Services.CreateScope();
        var discount = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Discounts.AsNoTracking().FirstOrDefault(d => d.Id == id);
        return discount == null ? null : JsonSerializer.Serialize(discount);
    }

    public List<Discount> AllDiscounts()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Discounts.AsNoTracking().ToList();
    }

    /// <summary>A fresh active tenant, so a deactivate or edit in one test cannot disturb another — a test
    /// acts as its owner by minting a login for <c>tenant.Id</c>.</summary>
    public Tenant AddTenant()
    {
        var id = $"f04-tenant-{Guid.NewGuid():N}";
        var tenant = new Tenant
        {
            Id = id,
            Name = id,
            DisplayName = "F04 tenant",
            ContactEmail = $"{id[^6..]}@example.com",
            Status = "active",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
        db.Tenants.Add(tenant);
        db.SaveChanges();
        return tenant;
    }

    public List<Tenant> AllTenants()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Tenants.AsNoTracking().ToList();
    }

    public string? SnapshotTenant(string id)
    {
        using var scope = Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Tenants.AsNoTracking().FirstOrDefault(t => t.Id == id);
        return tenant == null ? null : JsonSerializer.Serialize(tenant);
    }

    public Order? ReadOrder(string id)
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<FreestoreDbContext>().Orders.FirstOrDefault(o => o.Id == id);
    }

    public HttpClient ClientWithKey(string rawKey, string? tenantHeader = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", rawKey);
        if (tenantHeader != null) client.DefaultRequestHeaders.Add("X-Tenant-ID", tenantHeader);
        return client;
    }

    public HttpClient ClientWithJwt(string role, string? tenantId)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintJwt(role, tenantId));
        return client;
    }

    /// <summary>Signed with the API's own configured key and shaped like AuthController's tokens.</summary>
    private string MintJwt(string role, string? tenantId)
    {
        var jwt = Services.GetRequiredService<IConfiguration>().GetSection("Jwt");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt["SecretKey"]!));
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "test-user"),
            new(ClaimTypes.Email, "user@example.com"),
            new(ClaimTypes.Name, "Test User"),
            new(ClaimTypes.Role, role)
        };
        if (tenantId != null) claims.Add(new Claim(AppClaims.TenantId, tenantId));

        var token = new JwtSecurityToken(
            jwt["Issuer"], jwt["Audience"], claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;

        SqliteConnection.ClearAllPools(); // release the file handle before deleting
        foreach (var path in new[] { DbPath, DbPath + "-wal", DbPath + "-shm", DbPath + "-journal" })
        {
            try { File.Delete(path); } catch (IOException) { /* temp file; the OS cleans it up */ }
        }
    }
}
