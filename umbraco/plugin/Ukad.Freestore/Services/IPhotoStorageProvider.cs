using Ukad.Freestore.Models;

namespace Ukad.Freestore.Services;

/// <summary>
/// A pluggable external photo source. Implementations are stateless singletons;
/// credentials are passed per call so only one provider is ever "active" (the one
/// matching the stored settings' ProviderKey).
/// <para>
/// Provider packages are released on their own and accept every Ukad.Freestore version up to the next major (the
/// Ukad.Freestore.AzureBlob package depends on <c>[x.y.z, next major)</c>). So within a major, keep this interface and
/// the types it uses (<see cref="PhotoProviderSettings"/>, <see cref="PhotoTestResult"/>, <see cref="PhotoPage"/>,
/// <see cref="PhotoItem"/>) compatible: no removed or changed members and no new interface members, or a published
/// provider fails to load.
/// </para>
/// </summary>
public interface IPhotoStorageProvider
{
    /// <summary>Stable identifier stored in settings (e.g. "azure-blob").</summary>
    string Key { get; }

    string DisplayName { get; }

    Task<PhotoTestResult> TestConnectionAsync(PhotoProviderSettings settings);

    /// <summary>Lists photos one page at a time. Pass null token for the first page.</summary>
    Task<PhotoPage> ListPhotosAsync(PhotoProviderSettings settings, string? continuationToken, int pageSize);

    /// <summary>Uploads a photo and returns its publicly resolvable URL.</summary>
    Task<string> UploadAsync(PhotoProviderSettings settings, Stream content, string fileName, string contentType);
}
