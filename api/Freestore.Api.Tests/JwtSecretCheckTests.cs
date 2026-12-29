using Freestore.Api.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// The login tokens are signed with <c>Jwt:SecretKey</c>, and appsettings.json ships a development value that is
/// written in this repository. Outside Development a host that still has it (or none, or a short one) must not
/// start: anyone who has read the repository could otherwise sign their own administrator token.
/// </summary>
public class JwtSecretCheckTests
{
    private const string GoodKey = "a-long-random-value-that-is-not-from-the-repo-0123456789";

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void Validate(string environment, string? secret)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:SecretKey"] = secret })
            .Build();
        JwtSecretCheck.Validate(configuration, new FakeEnvironment(environment));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public void TheShippedDevelopmentKey_StopsTheStartup_OutsideDevelopment(string environment)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Validate(environment, JwtSecretCheck.ShippedDevelopmentKey));

        Assert.Contains("Jwt:SecretKey", ex.Message);
        Assert.Contains("Jwt__SecretKey", ex.Message); // the environment-variable spelling a deployment uses
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AMissingKey_StopsTheStartup_OutsideDevelopment(string? secret)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Validate("Production", secret));

        Assert.Contains("Jwt:SecretKey", ex.Message);
    }

    [Fact]
    public void AKeyShorterThanTheMinimum_StopsTheStartup_OutsideDevelopment()
    {
        var shortKey = new string('k', JwtSecretCheck.MinimumLength - 1);

        var ex = Assert.Throws<InvalidOperationException>(() => Validate("Production", shortKey));

        Assert.Contains(JwtSecretCheck.MinimumLength.ToString(), ex.Message);
    }

    [Fact]
    public void TheExactMinimumLength_IsAccepted_OutsideDevelopment()
    {
        Validate("Production", new string('k', JwtSecretCheck.MinimumLength));
    }

    [Fact]
    public void AnOwnKey_IsAccepted_OutsideDevelopment()
    {
        Validate("Production", GoodKey);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    public void Development_AcceptsWhateverIsConfigured_SoLocalRunsKeepWorking(string? secret)
    {
        Validate("Development", secret);
        Validate("Development", JwtSecretCheck.ShippedDevelopmentKey);
    }

    [Fact]
    public void TheShippedSettings_HoldExactlyTheValueTheCheckRejects()
    {
        // If someone edits the default in appsettings.json, the check has to follow, or the old value would pass.
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        Assert.Equal(JwtSecretCheck.ShippedDevelopmentKey, shipped["Jwt:SecretKey"]);
    }
}

/// <summary>A real Production host, as the Dockerfile starts it, that was given no key of its own.</summary>
public sealed class ProductionWithShippedKeyApiFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Jwt:SecretKey", JwtSecretCheck.ShippedDevelopmentKey);
    }
}

public class ProductionStartupTests
{
    [Fact]
    public void AProductionHost_WithTheShippedKey_DoesNotStart()
    {
        using var api = new ProductionWithShippedKeyApiFactory();

        var ex = Assert.ThrowsAny<Exception>(() => api.CreateClient());

        var chain = new List<string>();
        for (Exception? e = ex; e != null; e = e.InnerException) chain.Add(e.Message);
        Assert.Contains(chain, m => m.Contains("Jwt:SecretKey"));
    }
}
