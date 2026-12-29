using Microsoft.Extensions.DependencyInjection;
using Ukad.Freestore.Services;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

namespace Ukad.Freestore.AzureBlob;

/// <summary>
/// Adds Azure Blob Storage to the photo providers Freestore offers. Umbraco finds this composer on its own once
/// the package is installed; the Photo Provider tab lists whatever providers are registered.
/// </summary>
public class AzureBlobPhotoComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
        => builder.Services.AddSingleton<IPhotoStorageProvider, AzureBlobPhotoProvider>();
}
