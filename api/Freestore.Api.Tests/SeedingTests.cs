using System.Net;
using System.Net.Http.Json;
using Freestore.Api.Seeding;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F02: the demo data includes API keys that are written in the repository. A seeder that fills whatever
/// database it is pointed at hands those keys to anyone who has read the repository, so the demo data (and,
/// separately, the keys) are created only where the host allows it, and the keys are closed wherever they are not
/// allowed, in databases that already hold them.
/// </summary>
public class SeedingTests
{
    private static SqliteConnection NewDatabase()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        using var context = ContextOver(connection);
        context.Database.EnsureCreated();
        return connection;
    }

    private static FreestoreDbContext ContextOver(SqliteConnection connection)
        => new(new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite(connection).Options);

    // ── what a new database gets ─────────────────────────────────────────────

    [Fact]
    public void WithoutDemoData_ANewDatabaseStaysEmpty()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);

        DatabaseSeeder.SeedDatabase(context, SeedOptions.None);

        Assert.Empty(context.Tenants);
        Assert.Empty(context.Markets);
        Assert.Empty(context.Users);
        Assert.Empty(context.Products);
        Assert.Empty(context.Orders);
        Assert.Empty(context.ApiKeys);
    }

    [Fact]
    public void DemoDataWithoutKeys_SeedsTheDemoButNoApiKey()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);

        DatabaseSeeder.SeedDatabase(context, new SeedOptions { DemoData = true, DemoApiKeys = false });

        Assert.NotEmpty(context.Tenants);
        Assert.NotEmpty(context.Users);
        Assert.NotEmpty(context.Products);
        Assert.NotEmpty(context.Orders);
        Assert.Empty(context.ApiKeys);
    }

    [Fact]
    public void DemoDataWithKeys_SeedsExactlyThePublicKeys_StoredHashed()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);

        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);

        // The sweep and the seeder share one list: what is seeded is exactly what is known to be public.
        var seeded = context.ApiKeys.Select(k => k.KeyHash).ToList();
        Assert.Equal(
            PublicSeedKeys.All.Select(DataStore.HashApiKey).OrderBy(h => h),
            seeded.OrderBy(h => h));
        Assert.All(seeded, hash => Assert.True(PublicSeedKeys.IsPublic(hash)));
    }

    [Fact]
    public void AnExistingDatabase_IsLeftAlone_WhateverTheOptionsSay()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);
        var tenants = context.Tenants.Count();
        var keys = context.ApiKeys.Count();

        DatabaseSeeder.SeedDatabase(context, SeedOptions.None);

        Assert.Equal(tenants, context.Tenants.Count());
        Assert.Equal(keys, context.ApiKeys.Count());
    }

    [Fact]
    public void TheSeederNeverFallsBackToADefault_OptionsAreRequired()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);

        Assert.Throws<ArgumentNullException>(() => DatabaseSeeder.SeedDatabase(context, null!));
    }

    // ── closing the public keys in a database that holds them ────────────────

    [Fact]
    public void RevokePublicSeedKeys_ClosesEveryPublicKey_AndNothingElse()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);

        // One the deployment minted itself, and one the demo data already ships revoked (key-6).
        var own = new ApiKey
        {
            Id = "own-key", TenantId = "tenant-a", MarketId = "market-1", Name = "Real",
            KeyHash = DataStore.HashApiKey($"sk_live_{Guid.NewGuid():N}"), LastFourChars = "abcd",
            Status = "active", CreatedAt = DateTime.UtcNow
        };
        context.ApiKeys.Add(own);
        context.SaveChanges();
        var alreadyRevoked = context.ApiKeys.AsNoTracking().Single(k => k.Id == "key-6");
        var activePublic = context.ApiKeys.Count(k => k.Status == "active" && k.Id != "own-key");

        var revoked = DatabaseSeeder.RevokePublicSeedKeys(context);

        Assert.Equal(activePublic, revoked.Count);
        context.ChangeTracker.Clear();
        var keys = context.ApiKeys.AsNoTracking().ToList();

        Assert.Equal("active", keys.Single(k => k.Id == "own-key").Status);
        Assert.All(keys.Where(k => k.Id != "own-key"), k => Assert.Equal("revoked", k.Status));
        Assert.All(keys.Where(k => k.Id != "own-key" && k.Id != "key-6"), k =>
        {
            Assert.NotNull(k.RevokedAt);
            Assert.Equal("system (public seed key)", k.RevokedBy);
        });

        // A key that was already revoked keeps who revoked it and when.
        var stillRevoked = keys.Single(k => k.Id == "key-6");
        Assert.Equal(alreadyRevoked.RevokedBy, stillRevoked.RevokedBy);
        Assert.Equal(alreadyRevoked.RevokedAt, stillRevoked.RevokedAt);
    }

    [Fact]
    public void RevokePublicSeedKeys_IsRepeatable_ItRunsOnEveryStartup()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);

        Assert.NotEmpty(DatabaseSeeder.RevokePublicSeedKeys(context));
        Assert.Empty(DatabaseSeeder.RevokePublicSeedKeys(context));
    }

    [Fact]
    public void RevokePublicSeedKeys_OnADatabaseWithoutThem_DoesNothing()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);

        Assert.Empty(DatabaseSeeder.RevokePublicSeedKeys(context));
    }

    // ── the way back: opting in restores what the sweep closed ───────────────

    [Fact]
    public void RestorePublicSeedKeys_ReopensWhatTheSweepClosed_AndNothingElse()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);

        // Closed by a person before the sweep ever ran: not the sweep's to reopen.
        var byHand = context.ApiKeys.Single(k => k.Id == "key-3");
        byHand.Status = "revoked";
        byHand.RevokedAt = new DateTime(2025, 1, 1);
        byHand.RevokedBy = "admin@corp.com";
        context.SaveChanges();

        // A key that is not a public one but carries the sweep's name (cannot happen, so the filter is proven).
        context.ApiKeys.Add(new ApiKey
        {
            Id = "forged", TenantId = "tenant-a", MarketId = "market-1", Name = "Not public",
            KeyHash = DataStore.HashApiKey($"sk_live_{Guid.NewGuid():N}"), LastFourChars = "abcd",
            Status = "revoked", CreatedAt = DateTime.UtcNow, RevokedAt = DateTime.UtcNow, RevokedBy = "system (public seed key)"
        });
        context.SaveChanges();

        var closedBySweep = DatabaseSeeder.RevokePublicSeedKeys(context).Select(k => k.Id).ToList();
        var restored = DatabaseSeeder.RestorePublicSeedKeys(context);
        context.ChangeTracker.Clear();
        var keys = context.ApiKeys.AsNoTracking().ToDictionary(k => k.Id);

        Assert.Equal(closedBySweep.OrderBy(i => i), restored.Select(k => k.Id).OrderBy(i => i));
        Assert.All(closedBySweep, id =>
        {
            Assert.Equal("active", keys[id].Status);
            Assert.Null(keys[id].RevokedAt);
            Assert.Null(keys[id].RevokedBy);
        });

        Assert.Equal("revoked", keys["key-3"].Status);                  // a person closed it
        Assert.Equal("admin@corp.com", keys["key-3"].RevokedBy);
        Assert.Equal("revoked", keys["key-6"].Status);                  // the demo data ships it revoked
        Assert.Equal("revoked", keys["forged"].Status);                 // not a public key
    }

    [Fact]
    public void RestorePublicSeedKeys_UndoesTheSweep_AndIsRepeatable()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);
        var activeBefore = context.ApiKeys.Where(k => k.Status == "active").Select(k => k.Id).OrderBy(i => i).ToList();

        DatabaseSeeder.RevokePublicSeedKeys(context);
        Assert.Empty(context.ApiKeys.Where(k => k.Status == "active"));

        Assert.Equal(activeBefore.Count, DatabaseSeeder.RestorePublicSeedKeys(context).Count);
        Assert.Equal(activeBefore, context.ApiKeys.Where(k => k.Status == "active").Select(k => k.Id).OrderBy(i => i).ToList());
        Assert.Empty(DatabaseSeeder.RestorePublicSeedKeys(context));
    }

    [Fact]
    public void RestorePublicSeedKeys_OnADatabaseThatWasNeverSwept_DoesNothing()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);

        Assert.Empty(DatabaseSeeder.RestorePublicSeedKeys(context));
    }

    // ── which options a host gets ────────────────────────────────────────────

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static SeedOptions Resolve(string environment, params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();
        return SeedSettings.Resolve(configuration, new FakeEnvironment(environment));
    }

    [Theory]
    [InlineData("Development", true, true)]
    [InlineData("Production", false, false)]
    [InlineData("Staging", false, false)]
    [InlineData("", false, false)]
    public void TheEnvironmentDecidesWhenNothingIsConfigured(string environment, bool demoData, bool demoKeys)
    {
        var options = Resolve(environment);

        Assert.Equal(demoData, options.DemoData);
        Assert.Equal(demoKeys, options.DemoApiKeys);
    }

    [Fact]
    public void DemoDataInProduction_DoesNotBringTheKeys()
    {
        var options = Resolve("Production", ("Seed:DemoData", "true"));

        Assert.True(options.DemoData);
        Assert.False(options.DemoApiKeys); // a public demo site can have the catalog and still mint its own keys
    }

    [Fact]
    public void TheKeysNeedTheirOwnSetting_EvenInProduction()
    {
        var options = Resolve("Production", ("Seed:DemoData", "true"), ("Seed:DemoApiKeys", "true"));

        Assert.True(options.DemoData);
        Assert.True(options.DemoApiKeys);
    }

    [Fact]
    public void Development_CanSwitchEitherOff()
    {
        var options = Resolve("Development", ("Seed:DemoApiKeys", "false"));

        Assert.True(options.DemoData);
        Assert.False(options.DemoApiKeys);
        Assert.False(Resolve("Development", ("Seed:DemoData", "false")).DemoData);
    }

    [Fact]
    public void ANullSetting_MeansNotSet_SoTheEnvironmentStillDecides()
    {
        // appsettings.json lists both as null so they can be found; that must not read as "false".
        var options = Resolve("Development", ("Seed:DemoData", null), ("Seed:DemoApiKeys", null));

        Assert.True(options.DemoData);
        Assert.True(options.DemoApiKeys);
    }

    [Fact]
    public void ASettingThatIsNotABoolean_StopsTheStartup_NamingIt()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Resolve("Production", ("Seed:DemoData", "maybe")));

        Assert.Contains("Seed:DemoData", ex.Message);
    }

    [Fact]
    public void TheShippedSettings_LeaveTheDecisionToTheEnvironment()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Null(shipped.GetValue<bool?>("Seed:DemoData"));
        Assert.Null(shipped.GetValue<bool?>("Seed:DemoApiKeys"));
    }
}

/// <summary>A Production host (the Dockerfile's default) over a database as an older deployment has it: seeded
/// with the demo data and the public keys before any gate existed.</summary>
public sealed class PreSeededProductionApiFactory : ApiFactory
{
    public PreSeededProductionApiFactory()
    {
        using var context = new FreestoreDbContext(
            new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite($"Data Source={DbPath}").Options);
        context.Database.EnsureCreated();
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
    }
}

/// <summary>A Production host on a new database, with the first administrator supplied the way a deployment does.</summary>
public sealed class AdminOnlyProductionApiFactory : ApiFactory
{
    public const string AdminEmail = "owner@corp.com";
    public const string AdminPassword = "s3cret-pw-for-tests";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Admin:Email", AdminEmail);
        builder.UseSetting("Admin:Password", AdminPassword);
    }
}

/// <summary>A Production host that asks for the demo data (a public demo site) and nothing else.</summary>
public sealed class DemoDataProductionApiFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Seed:DemoData", "true");
    }
}

/// <summary>A Production host that explicitly asks for the demo data and the public keys.</summary>
public sealed class DemoKeysProductionApiFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Seed:DemoData", "true");
        builder.UseSetting("Seed:DemoApiKeys", "true");
    }
}

internal static class SeedingHostExtensions
{
    public static T Query<T>(this ApiFactory api, Func<FreestoreDbContext, T> read)
    {
        using var scope = api.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<FreestoreDbContext>());
    }

    public static async Task<HttpStatusCode> StatusWithKey(this ApiFactory api, string rawKey)
        => (await api.ClientWithKey(rawKey).GetAsync("api/v1/orders")).StatusCode;
}

/// <summary>Deploying a build with the gate over a database that already holds the public keys closes them.</summary>
[Collection("DataStore")]
public class PublicKeysInAnExistingDatabaseTests : IClassFixture<PreSeededProductionApiFactory>
{
    private readonly PreSeededProductionApiFactory _api;

    public PublicKeysInAnExistingDatabaseTests(PreSeededProductionApiFactory api) => _api = api;

    [Fact]
    public void Host_IsProduction()
    {
        Assert.Equal("Production", _api.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName);
    }

    [Fact]
    public async Task EveryPublicKey_IsRefused_ThoughTheDatabaseHeldThem()
    {
        // The pre-seeded database really did hold them (the demo data is still there)...
        Assert.NotEmpty(_api.Query(db => db.Tenants.ToList()));

        // ...and none of them opens anything any more.
        foreach (var key in PublicSeedKeys.All)
            Assert.Equal(HttpStatusCode.Unauthorized, await _api.StatusWithKey(key));
    }

    [Fact]
    public void TheRowsAreRevoked_NotDeleted()
    {
        var keys = _api.Query(db => db.ApiKeys.AsNoTracking().ToList())
            .Where(k => PublicSeedKeys.IsPublic(k.KeyHash)).ToList();

        Assert.Equal(PublicSeedKeys.All.Count, keys.Count);
        Assert.All(keys, k => Assert.Equal("revoked", k.Status));
    }

    [Fact]
    public async Task AKeyTheDeploymentMintedItself_KeepsWorking()
    {
        Assert.Equal(HttpStatusCode.OK, await _api.StatusWithKey(ApiFactory.KeyTenantA));
    }
}

/// <summary>The production default: nothing is seeded, and the first administrator is the configured one.</summary>
[Collection("DataStore")]
public class NewProductionDatabaseTests : IClassFixture<AdminOnlyProductionApiFactory>
{
    private readonly AdminOnlyProductionApiFactory _api;

    public NewProductionDatabaseTests(AdminOnlyProductionApiFactory api) => _api = api;

    [Fact]
    public void Host_IsProduction()
    {
        Assert.Equal("Production", _api.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName);
    }

    [Fact]
    public void NothingIsSeeded_ExceptTheConfiguredAdministrator()
    {
        Assert.Empty(_api.Query(db => db.Tenants.ToList()));
        Assert.Empty(_api.Query(db => db.Markets.ToList()));
        Assert.Empty(_api.Query(db => db.Products.ToList()));
        Assert.Empty(_api.Query(db => db.Orders.ToList()));

        var user = Assert.Single(_api.Query(db => db.Users.AsNoTracking().ToList()));
        Assert.Equal(AdminOnlyProductionApiFactory.AdminEmail, user.Email);
    }

    [Fact]
    public async Task TheConfiguredAdministrator_CanLogIn_AndTheDemoLoginsDoNotExist()
    {
        var client = _api.CreateClient();

        var configured = await client.PostAsJsonAsync("api/v1/auth/login",
            new { email = AdminOnlyProductionApiFactory.AdminEmail, password = AdminOnlyProductionApiFactory.AdminPassword });
        var demo = await client.PostAsJsonAsync("api/v1/auth/login",
            new { email = "admin@platform.com", password = "password123" });

        Assert.Equal(HttpStatusCode.OK, configured.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, demo.StatusCode);
    }

    [Fact]
    public async Task NoPublicKeyExists_SoNoneWorks()
    {
        Assert.DoesNotContain(_api.Query(db => db.ApiKeys.AsNoTracking().ToList()), k => PublicSeedKeys.IsPublic(k.KeyHash));

        foreach (var key in PublicSeedKeys.All)
            Assert.Equal(HttpStatusCode.Unauthorized, await _api.StatusWithKey(key));
    }
}

/// <summary>A public demo site: the catalog without the keys, unless the keys are asked for too.</summary>
[Collection("DataStore")]
public class DemoDataInProductionTests : IClassFixture<DemoDataProductionApiFactory>, IClassFixture<DemoKeysProductionApiFactory>
{
    private readonly DemoDataProductionApiFactory _dataOnly;
    private readonly DemoKeysProductionApiFactory _withKeys;

    public DemoDataInProductionTests(DemoDataProductionApiFactory dataOnly, DemoKeysProductionApiFactory withKeys)
    {
        _dataOnly = dataOnly;
        _withKeys = withKeys;
    }

    [Fact]
    public async Task DemoDataAlone_SeedsTheCatalog_ButNoPublicKey()
    {
        // (The factories share the process-wide DataStore, which the last host started owns, so what is asserted
        // here is read from the factory's own database, and requests go to the factory under test.)
        Assert.NotEmpty(_dataOnly.Query(db => db.Tenants.ToList()));
        Assert.DoesNotContain(_dataOnly.Query(db => db.ApiKeys.AsNoTracking().ToList()), k => PublicSeedKeys.IsPublic(k.KeyHash));

        Assert.Equal(HttpStatusCode.OK, await _dataOnly.StatusWithKey(ApiFactory.KeyTenantA));
        Assert.Equal(HttpStatusCode.Unauthorized, await _dataOnly.StatusWithKey(PublicSeedKeys.DemoStore));
    }

    [Fact]
    public async Task AskingForTheKeysToo_KeepsThemWorking()
    {
        var keys = _withKeys.Query(db => db.ApiKeys.AsNoTracking().ToList()).Where(k => PublicSeedKeys.IsPublic(k.KeyHash)).ToList();

        Assert.Equal(PublicSeedKeys.All.Count, keys.Count);
        Assert.Contains(keys, k => k.Status == "active");
        Assert.Equal(HttpStatusCode.OK, await _withKeys.StatusWithKey(PublicSeedKeys.Online));
    }
}

/// <summary>
/// A deployment whose database an earlier start already swept (the public keys were revoked), now started with
/// <c>Seed:DemoApiKeys</c> on: what something may still be using comes back without any database editing.
/// </summary>
public sealed class SweptThenOptedInProductionApiFactory : ApiFactory
{
    public SweptThenOptedInProductionApiFactory()
    {
        using var context = new FreestoreDbContext(
            new DbContextOptionsBuilder<FreestoreDbContext>().UseSqlite($"Data Source={DbPath}").Options);
        context.Database.EnsureCreated();
        DatabaseSeeder.SeedDatabase(context, SeedOptions.Demo);
        DatabaseSeeder.RevokePublicSeedKeys(context); // the earlier start
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Seed:DemoApiKeys", "true");
    }
}

[Collection("DataStore")]
public class OptingInRestoresTheKeysTests : IClassFixture<SweptThenOptedInProductionApiFactory>
{
    private readonly SweptThenOptedInProductionApiFactory _api;

    public OptingInRestoresTheKeysTests(SweptThenOptedInProductionApiFactory api) => _api = api;

    [Fact]
    public async Task TheKeysTheEarlierStartRevoked_WorkAgain()
    {
        Assert.Equal(HttpStatusCode.OK, await _api.StatusWithKey(PublicSeedKeys.Online));
        Assert.Equal(HttpStatusCode.OK, await _api.StatusWithKey(PublicSeedKeys.DemoStore));
    }

    [Fact]
    public async Task AKeyTheDemoDataShipsRevoked_StaysRevoked()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await _api.StatusWithKey(PublicSeedKeys.OnlineTesting));
    }
}
