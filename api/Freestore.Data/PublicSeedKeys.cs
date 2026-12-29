namespace Freestore.Data;

/// <summary>
/// The API keys the demo data ships with. They are written in this repository, so everyone has them: fixtures
/// for local development (the sample storefronts are configured with them), never credentials. They are only
/// created when <see cref="SeedOptions.DemoApiKeys"/> is on, and anywhere else a key found in the database is
/// revoked at startup (<see cref="DatabaseSeeder.RevokePublicSeedKeys"/>), because a database that ever held one
/// has handed its access to anyone who has read the repository.
/// <para>
/// This list is the single source for both: the seeder creates exactly these keys, and the sweep revokes exactly
/// these, so adding a demo key here is all it takes for both to know about it.
/// </para>
/// </summary>
public static class PublicSeedKeys
{
    public const string DemoStore = "sk_demo_downtown_main_4f2a";
    public const string DemoStoreDevelopment = "sk_demo_downtown_dev_8c1e";
    public const string Airport = "sk_demo_airport_main_b37d";
    public const string Online = "sk_demo_online_main_e905";
    public const string OnlineBackup = "sk_demo_online_backup_61fa";
    public const string OnlineTesting = "sk_demo_online_test_d248";
    public const string Mall = "sk_demo_mall_main_97b3";
    public const string Sample = "sk_demo_sample_main_2ec6";
    public const string SampleDevelopment = "sk_demo_sample_dev_a58f";

    public static IReadOnlyList<string> All { get; } =
    [
        DemoStore, DemoStoreDevelopment, Airport, Online, OnlineBackup, OnlineTesting, Mall, Sample, SampleDevelopment
    ];

    private static readonly HashSet<string> Hashes = All.Select(DataStore.HashApiKey).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether a stored key hash belongs to one of the public keys.</summary>
    public static bool IsPublic(string keyHash) => Hashes.Contains(keyHash);
}
