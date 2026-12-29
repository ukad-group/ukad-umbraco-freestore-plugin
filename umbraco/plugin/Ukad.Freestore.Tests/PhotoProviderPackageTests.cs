using Ukad.Freestore.AzureBlob;
using Ukad.Freestore.Composers;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ukad.Freestore.Tests;

/// <summary>
/// Azure Blob Storage photos are a separate package (Ukad.Freestore.AzureBlob), so Ukad.Freestore does not bring the
/// Azure SDK into every site. The photo settings list whichever providers are installed, and the backoffice builds its
/// provider list from that. CI also checks the packed .nuspec has no Azure dependency.
/// </summary>
public class PhotoProviderPackageTests
{
    [Fact]
    public void The_core_assembly_references_no_Azure_assembly()
    {
        var azure = typeof(CommerceComposer).Assembly.GetReferencedAssemblies()
            .Where(a => a.Name?.StartsWith("Azure", StringComparison.OrdinalIgnoreCase) == true)
            .Select(a => a.Name)
            .ToList();

        Assert.Empty(azure);
    }

    [Fact]
    public void Settings_list_no_provider_when_none_is_installed()
    {
        var dto = GetSettings(new FakeKeyValueService());

        Assert.Empty(dto.Providers);
    }

    [Fact]
    public void Settings_list_the_installed_providers()
    {
        var dto = GetSettings(new FakeKeyValueService(), new AzureBlobPhotoProvider());

        var provider = Assert.Single(dto.Providers);
        Assert.Equal("azure-blob", provider.Key);
        Assert.Equal("Azure Blob Storage", provider.DisplayName);
    }

    [Fact]
    public void Saving_a_provider_that_is_not_installed_is_refused()
    {
        var keyValues = new FakeKeyValueService();
        var controller = Controller(keyValues);

        var result = controller.SaveSettings(
            new PhotoProviderSettings { ProviderKey = "azure-blob", ConnectionString = "x", ContainerName = "photos" });

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("not installed", bad.Value as string);
        Assert.Empty(keyValues.Store);
    }

    [Fact]
    public void A_saved_provider_can_be_turned_off_after_its_package_is_removed()
    {
        var keyValues = new FakeKeyValueService();
        Controller(keyValues, new AzureBlobPhotoProvider()).SaveSettings(
            new PhotoProviderSettings { ProviderKey = "azure-blob", ConnectionString = "UseDevelopmentStorage=true", ContainerName = "photos" });

        var result = Controller(keyValues).SaveSettings(new PhotoProviderSettings { ProviderKey = "" });

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(GetSettings(keyValues).ProviderKey);
    }

    private static PhotoProviderSettingsDto GetSettings(FakeKeyValueService keyValues, params IPhotoStorageProvider[] providers)
    {
        var ok = Assert.IsType<OkObjectResult>(Controller(keyValues, providers).GetSettings());
        return Assert.IsType<PhotoProviderSettingsDto>(ok.Value);
    }

    private static PhotoProviderApiController Controller(FakeKeyValueService keyValues, params IPhotoStorageProvider[] providers)
        => new(
            new PhotoProviderSettingsService(keyValues, new EphemeralDataProtectionProvider(), NullLogger<PhotoProviderSettingsService>.Instance),
            providers);
}
