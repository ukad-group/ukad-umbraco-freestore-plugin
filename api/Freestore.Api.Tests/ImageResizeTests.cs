using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// <c>GET files/resize</c> decodes a stored image anonymously, scales it and re-encodes it as JPEG. Nothing else in
/// the suite goes through the decoder (the other resize test returns the original bytes when no size is given),
/// so this is what catches a change to the imaging package that breaks the endpoint: each format it reads is
/// decoded, scaled and re-encoded.
/// </summary>
[Collection("DataStore")]
public class ImageResizeTests : IClassFixture<ApiFactory>, IDisposable
{
    private readonly ApiFactory _api;
    private readonly string _apiRoot;
    private readonly List<string> _cleanup = new();

    public ImageResizeTests(ApiFactory api)
    {
        _api = api;
        _apiRoot = api.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
    }

    public void Dispose()
    {
        foreach (var path in _cleanup)
        {
            try { File.Delete(path); }
            catch (IOException) { /* gitignored scratch; nothing depends on it */ }
        }
    }

    /// <summary>A real image in the API's uploads folder (gitignored), removed after the test.</summary>
    private string Plant(IImageEncoder encoder, string extension, int width, int height, Action<Image>? decorate = null)
    {
        var dir = Path.Combine(_apiRoot, "uploads", ApiFactory.TenantA, ApiFactory.MarketA);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"f51-{Guid.NewGuid():N}.{extension}");

        using var image = new Image<Rgba32>(width, height, new Rgba32(30, 120, 200));
        decorate?.Invoke(image);
        image.Save(path, encoder);

        _cleanup.Add(path);
        return path;
    }

    /// <summary>The formats an upload may have; nothing else is decoded.</summary>
    public static TheoryData<string> Formats => new() { "png", "jpg", "gif", "webp" };

    /// <summary>Formats ImageSharp can read but resize must not: TIFF is where the 3.1.12 decoder bugs are.</summary>
    public static TheoryData<string> RefusedFormats => new() { "tiff", "bmp" };

    private static IImageEncoder EncoderFor(string format) => format switch
    {
        "png" => new PngEncoder(),
        "jpg" => new JpegEncoder(),
        "gif" => new GifEncoder(),
        "bmp" => new BmpEncoder(),
        "webp" => new WebpEncoder(),
        "tiff" => new TiffEncoder(),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Resize_ScalesARealImageDown_KeepingItsProportions(string format)
    {
        var file = Plant(EncoderFor(format), format, width: 40, height: 20);

        var response = await _api.CreateClient().GetAsync(
            $"api/v1/files/resize/{ApiFactory.TenantA}/{ApiFactory.MarketA}/{Path.GetFileName(file)}?width=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);

        using var scaled = Image.Load(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(10, scaled.Width);
        Assert.Equal(5, scaled.Height);
    }

    [Fact]
    public async Task Resize_FitsTheImageInsideBothLimits()
    {
        var file = Plant(new PngEncoder(), "png", width: 40, height: 20);

        var response = await _api.CreateClient().GetAsync(
            $"api/v1/files/resize/{ApiFactory.TenantA}/{ApiFactory.MarketA}/{Path.GetFileName(file)}?width=30&height=4");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scaled = Image.Load(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(8, scaled.Width);   // 40x20 scaled to fit 30x4: the height limit decides
        Assert.Equal(4, scaled.Height);
    }

    /// <summary>
    /// The upload checks only the extension and the decoder goes by content, so the attack is a TIFF saved under an
    /// image name. Resize must refuse it rather than hand it to the TIFF decoder.
    /// </summary>
    [Theory]
    [MemberData(nameof(RefusedFormats))]
    public async Task Resize_RefusesOtherFormats_EvenUnderAnImageName(string format)
    {
        var file = Plant(EncoderFor(format), "png", width: 40, height: 20);

        var response = await _api.CreateClient().GetAsync(
            $"api/v1/files/resize/{ApiFactory.TenantA}/{ApiFactory.MarketA}/{Path.GetFileName(file)}?width=10");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    /// <summary>Metadata is not decoded at all (that is where the ICC profile bug is), so none reaches the copy.</summary>
    [Fact]
    public async Task Resize_DropsTheOriginalsMetadata()
    {
        var file = Plant(new JpegEncoder(), "jpg", width: 40, height: 20, decorate: image =>
        {
            image.Metadata.ExifProfile = new ExifProfile();
            image.Metadata.ExifProfile.SetValue(ExifTag.Software, "camera");
        });

        var response = await _api.CreateClient().GetAsync(
            $"api/v1/files/resize/{ApiFactory.TenantA}/{ApiFactory.MarketA}/{Path.GetFileName(file)}?width=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scaled = Image.Load(await response.Content.ReadAsByteArrayAsync());
        Assert.Null(scaled.Metadata.ExifProfile);
    }
}
