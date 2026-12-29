namespace Freestore.Data;

/// <summary>
/// What <see cref="DatabaseSeeder.SeedDatabase"/> may put into a database that has no tenants yet. Chosen by the
/// host from its environment and configuration (<c>Seed:*</c>), never by default: a seeder that fills whatever
/// database it is pointed at will one day fill a production one.
/// <list type="bullet">
/// <item><see cref="DemoData"/>: the sample tenants, stores, catalog, orders and the "password123" demo users.
/// Without it a new database stays empty and the first administrator comes from <c>Admin:Email</c> /
/// <c>Admin:Password</c>.</item>
/// <item><see cref="DemoApiKeys"/>: the API keys in <see cref="PublicSeedKeys"/>, which are public. Kept apart
/// from the data because they are the part that is dangerous to leave switched on: a demo site can have the
/// sample catalog and still have every key created through the admin.</item>
/// </list>
/// </summary>
public sealed record SeedOptions
{
    public bool DemoData { get; init; }
    public bool DemoApiKeys { get; init; }

    /// <summary>Nothing: the production default.</summary>
    public static SeedOptions None { get; } = new();

    /// <summary>Everything: local development and the test host.</summary>
    public static SeedOptions Demo { get; } = new() { DemoData = true, DemoApiKeys = true };
}
