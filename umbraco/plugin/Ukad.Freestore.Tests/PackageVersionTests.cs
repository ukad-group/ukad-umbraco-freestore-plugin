using System.Text.Json;
using System.Xml.Linq;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F29: the version is written in two places, the csproj (what NuGet shows) and
/// wwwroot/umbraco-package.json (what the Umbraco backoffice shows). They drifted once
/// (1.6.20 vs 1.6.21). The csproj is the source; this fails when the manifest does not match. (The Azure Blob add-on has a version
/// of its own; CI checks the range of core versions its package accepts.)
/// </summary>
public class PackageVersionTests
{
    [Fact]
    public void Manifest_version_matches_the_csproj_version()
    {
        var pluginDir = FindPluginDirectory();

        var csproj = XDocument.Load(Path.Combine(pluginDir, "Ukad.Freestore.csproj"));
        var csprojVersion = csproj.Descendants("Version").Select(e => e.Value.Trim()).FirstOrDefault();

        using var manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(pluginDir, "wwwroot", "umbraco-package.json")));
        var manifestVersion = manifest.RootElement.GetProperty("version").GetString();

        Assert.False(string.IsNullOrEmpty(csprojVersion), "<Version> is missing from the plugin csproj");
        Assert.Equal(csprojVersion, manifestVersion);
    }

    private static string FindPluginDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Ukad.Freestore");
            if (File.Exists(Path.Combine(candidate, "Ukad.Freestore.csproj")))
                return candidate;
        }
        throw new DirectoryNotFoundException("Could not find the plugin project above " + AppContext.BaseDirectory);
    }
}
