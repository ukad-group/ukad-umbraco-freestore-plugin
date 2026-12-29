using System.Text.Json;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F31: umbraco-marketplace.json at the repository root is what the Umbraco Marketplace reads for the
/// listing (category, links, screenshots). It is only read from the default branch, so a broken link
/// would show up on the live listing, not in a build. The schema itself is checked by the Marketplace
/// validator (https://marketplace.umbraco.com/validate); these tests cover what the schema cannot:
/// that the screenshots it names exist in this repository.
/// </summary>
public class MarketplaceListingTests
{
    // Screenshots are served from the default branch of this repository.
    private const string RawPrefix = "https://raw.githubusercontent.com/ukad-group/ukad-umbraco-freestore-plugin/main/";

    [Fact]
    public void Every_url_in_the_listing_is_absolute_http_or_https()
    {
        using var listing = LoadListing(out _);

        var urls = CollectUrls(listing.RootElement, "").ToList();

        Assert.NotEmpty(urls);
        Assert.All(urls, url =>
        {
            var ok = Uri.TryCreate(url.Value, UriKind.Absolute, out var uri)
                     && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
            Assert.True(ok, $"{url.Path} is not an absolute http(s) URL: '{url.Value}'");
        });
    }

    [Fact]
    public void Every_screenshot_is_a_file_in_this_repository()
    {
        using var listing = LoadListing(out var repoRoot);

        var screenshots = listing.RootElement.GetProperty("Screenshots").EnumerateArray()
            .Select(s => s.GetProperty("ImageUrl").GetString() ?? "")
            .ToList();

        Assert.NotEmpty(screenshots);
        Assert.All(screenshots, url =>
        {
            Assert.StartsWith(RawPrefix, url);
            var relative = url[RawPrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            Assert.True(File.Exists(Path.Combine(repoRoot, relative)),
                $"Screenshot '{url}' has no file at '{relative}': renamed or moved without updating umbraco-marketplace.json?");
        });
    }

    private static JsonDocument LoadListing(out string repoRoot)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "umbraco-marketplace.json");
            if (File.Exists(candidate))
            {
                repoRoot = dir.FullName;
                return JsonDocument.Parse(File.ReadAllText(candidate));
            }
        }
        throw new FileNotFoundException("umbraco-marketplace.json not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Every string property named *Url, at any depth (the schema's own rule for URL fields).</summary>
    private static IEnumerable<(string Path, string Value)> CollectUrls(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var childPath = path + "/" + property.Name;
                    if (property.Name.EndsWith("Url", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.String)
                        yield return (childPath, property.Value.GetString() ?? "");
                    else
                        foreach (var url in CollectUrls(property.Value, childPath))
                            yield return url;
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    foreach (var url in CollectUrls(item, path + "/" + i++))
                        yield return url;
                break;
        }
    }
}
