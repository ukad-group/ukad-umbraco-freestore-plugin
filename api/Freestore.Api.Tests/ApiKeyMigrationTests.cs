using System.Net;
using Freestore.Data;
using Freestore.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F05: an existing database (the deployed one included) still holds keys seeded as
/// <c>hash_of_&lt;key&gt;</c>, and the handler no longer accepts that form. They have to be rewritten at
/// startup without anyone losing a working key, and the lookup by hash needs its index even on a database
/// created before the model declared one.
/// </summary>
[Collection("DataStore")]
public class ApiKeyMigrationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public ApiKeyMigrationTests(ApiFactory api) => _api = api;

    // ── Converting existing rows ────────────────────────────────────────────

    [Fact]
    public void MigrateLegacyApiKeyHashes_RewritesLegacyRowsAsSha256_AndLeavesEverythingElse()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        context.ApiKeys.AddRange(
            Key("legacy-active", "hash_of_raw-a"),
            Key("legacy-revoked", "hash_of_raw-b", status: "revoked"),
            Key("already-hashed", DataStore.HashApiKey("raw-c")),
            // not the legacy format, though a SQL LIKE for 'hash_of_%' would match it ('_' is a wildcard)
            Key("lookalike", "hashXof_raw-d"));
        context.SaveChanges();

        var converted = DatabaseSeeder.MigrateLegacyApiKeyHashes(context);

        Assert.Equal(2, converted);
        var byId = context.ApiKeys.AsNoTracking().ToDictionary(k => k.Id);
        Assert.Equal(DataStore.HashApiKey("raw-a"), byId["legacy-active"].KeyHash);
        Assert.Equal(DataStore.HashApiKey("raw-b"), byId["legacy-revoked"].KeyHash);
        Assert.Equal("revoked", byId["legacy-revoked"].Status);   // only the hash changes
        Assert.Equal(DataStore.HashApiKey("raw-c"), byId["already-hashed"].KeyHash);
        Assert.Equal("hashXof_raw-d", byId["lookalike"].KeyHash);
    }

    [Fact]
    public void MigrateLegacyApiKeyHashes_IsRepeatable_ItRunsOnEveryStartup()
    {
        using var connection = NewDatabase();
        using var context = ContextOver(connection);
        context.ApiKeys.Add(Key("legacy", "hash_of_raw-a"));
        context.SaveChanges();

        Assert.Equal(1, DatabaseSeeder.MigrateLegacyApiKeyHashes(context));
        Assert.Equal(0, DatabaseSeeder.MigrateLegacyApiKeyHashes(context));

        Assert.Equal(DataStore.HashApiKey("raw-a"), context.ApiKeys.AsNoTracking().Single().KeyHash);
    }

    /// <summary>The point of "lossless": the integration holding the key keeps working after the upgrade.</summary>
    [Fact]
    public async Task AKeyStoredInTheLegacyFormat_KeepsWorkingOnceMigrated_ButNotBefore()
    {
        var raw = $"sk_test_f05_{Guid.NewGuid():N}";
        var id = $"f05-legacy-{Guid.NewGuid():N}";
        using (var scope = _api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
            db.ApiKeys.Add(Key(id, "hash_of_" + raw, tenantId: ApiFactory.TenantA, marketId: ApiFactory.MarketA));
            db.SaveChanges();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.ClientWithKey(raw).GetAsync("api/v1/orders")).StatusCode);

        using (var scope = _api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();
            DatabaseSeeder.MigrateLegacyApiKeyHashes(db);
        }

        Assert.Equal(HttpStatusCode.OK, (await _api.ClientWithKey(raw).GetAsync("api/v1/orders")).StatusCode);
    }

    // ── The index behind the lookup ─────────────────────────────────────────

    [Fact]
    public void EnsureApiKeyHashIndex_AddsTheIndexToAnExistingDatabase_AndIsRepeatable()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        connection.Open();
        // An "old" database: the table exists, without the index
        Execute(connection, "CREATE TABLE ApiKeys (Id TEXT NOT NULL PRIMARY KEY, KeyHash TEXT NOT NULL)");
        Execute(connection, "INSERT INTO ApiKeys (Id, KeyHash) VALUES ('k1', 'x')");

        using var context = ContextOver(connection);
        SchemaUpgrader.EnsureApiKeyHashIndex(context);
        SchemaUpgrader.EnsureApiKeyHashIndex(context);

        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_ApiKeys_KeyHash'"));
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM ApiKeys"));   // data preserved
    }

    /// <summary>
    /// The upgrader must name it exactly as EF does, or a database created fresh and one upgraded in place
    /// would each end up with a different (or a doubled) index on the same column.
    /// </summary>
    [Fact]
    public void EnsureApiKeyHashIndex_UsesTheNameEfGivesTheIndex()
    {
        using var connection = NewDatabase();

        Assert.Equal(1L, Scalar(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_ApiKeys_KeyHash'"));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static ApiKey Key(
        string id,
        string keyHash,
        string status = "active",
        string tenantId = "tenant-a",
        string marketId = "market-1") => new()
    {
        Id = id,
        TenantId = tenantId,
        MarketId = marketId,
        Name = id,
        KeyHash = keyHash,
        LastFourChars = "0000",
        Status = status,
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>A schema created by EF, as a fresh install gets it.</summary>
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

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
}
