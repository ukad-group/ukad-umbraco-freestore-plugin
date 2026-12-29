using Freestore.Data;

namespace Freestore.Api.Seeding;

/// <summary>
/// Decides what the seeder may create in this host: the demo data and the public demo API keys, each on in
/// Development and off everywhere else, and each overridable in configuration (<c>Seed:DemoData</c>,
/// <c>Seed:DemoApiKeys</c>, e.g. <c>Seed__DemoData=true</c> as an environment variable) for a public demo site.
/// <para>
/// The default is the environment, not "whatever the database looks like": ASP.NET reads the environment from
/// <c>ASPNETCORE_ENVIRONMENT</c>, the Dockerfile sets it to Production, and the launch profile sets Development
/// for <c>dotnet run</c>, so a deployment is safe unless someone writes a setting that says otherwise.
/// </para>
/// </summary>
public static class SeedSettings
{
    public static SeedOptions Resolve(IConfiguration configuration, IHostEnvironment environment)
    {
        var development = environment.IsDevelopment();

        return new SeedOptions
        {
            DemoData = configuration.GetValue<bool?>("Seed:DemoData") ?? development,
            DemoApiKeys = configuration.GetValue<bool?>("Seed:DemoApiKeys") ?? development
        };
    }
}
