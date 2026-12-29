using System.Net;
using System.Text.Json;
using Freestore.Api.Controllers;
using Freestore.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace Freestore.Api.Tests;

/// <summary>
/// F45 + F04: file upload and delete took no credential — the only "authentication" was that an
/// <c>X-User-ID</c> header was non-empty — and built the path <c>uploads/{tenant}/{market}/{file}</c> from
/// headers and the URL without looking at them. So anyone could write into, or delete from, any store's
/// folder, and a name such as <c>../../tenant-b/…</c> walked out of the folder altogether.
/// <para>
/// Now: upload and delete need a login or API key; the tenant in the header must be the caller's and the
/// market a real store of that tenant (403 otherwise); and tenant, market and file name must each be a plain
/// name — never a path. Reading a resized image stays anonymous (storefronts render product images from it),
/// but it gets the same plain-name rule, so it can only ever read inside <c>uploads/{tenant}/{market}</c>.
/// </para>
/// <para>
/// The "who may call" and "which tenant" rules are driven over HTTP through the real pipeline. The
/// plain-name rule is checked by calling the controller directly against a throwaway directory, because
/// whether an encoded slash in a URL reaches the controller at all depends on the web server — the
/// controller must refuse it either way.
/// </para>
/// </summary>
[Collection("DataStore")]
public class FilesIsolationTests : IClassFixture<ApiFactory>, IDisposable
{
    private readonly ApiFactory _api;
    private readonly string _apiRoot;                       // the API's real content root (uploads/ is gitignored)
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"f04-files-{Guid.NewGuid():N}");
    private readonly List<string> _cleanup = new();

    public FilesIsolationTests(ApiFactory api)
    {
        _api = api;
        _apiRoot = api.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        foreach (var path in _cleanup)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (IOException) { /* gitignored scratch; nothing depends on it */ }
        }
        try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
    }

    /// <summary>A file in the API's real uploads folder, removed after the test.</summary>
    private string Plant(string tenant, string market)
    {
        var dir = Path.Combine(_apiRoot, "uploads", tenant, market);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"f04-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [1, 2, 3]);
        _cleanup.Add(path);
        return path;
    }

    private static MultipartFormDataContent Png()
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("image/png");
        content.Add(file, "files", "x.png");
        return content;
    }

    private static HttpRequestMessage Upload(string? tenant, string? market)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/files/upload") { Content = Png() };
        request.Headers.Add("X-User-ID", "tester"); // the controller's own (weak) check, kept
        if (tenant != null) request.Headers.Add("X-Tenant-ID", tenant);
        if (market != null) request.Headers.Add("X-Market-ID", market);
        return request;
    }

    private static HttpRequestMessage Delete(string fileName, string? tenant, string? market)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"api/v1/files/{fileName}");
        request.Headers.Add("X-User-ID", "tester");
        if (tenant != null) request.Headers.Add("X-Tenant-ID", tenant);
        if (market != null) request.Headers.Add("X-Market-ID", market);
        return request;
    }

    private HttpClient LoginOf(string tenant) => _api.ClientWithJwt(UserRoles.TenantAdmin, tenant);
    private int FilesIn(string tenant, string market)
    {
        var dir = Path.Combine(_apiRoot, "uploads", tenant, market);
        return Directory.Exists(dir) ? Directory.GetFiles(dir).Length : 0;
    }

    // ── no credential at all (F45) ───────────────────────────────────────────

    [Fact]
    public async Task Upload_Anonymous_IsRefused_AndWritesNothing()
    {
        var before = FilesIn(ApiFactory.TenantA, ApiFactory.MarketA);

        var response = await _api.CreateClient().SendAsync(Upload(ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, FilesIn(ApiFactory.TenantA, ApiFactory.MarketA));
    }

    [Fact]
    public async Task Delete_Anonymous_IsRefused_AndLeavesTheFile()
    {
        var file = Plant(ApiFactory.TenantA, ApiFactory.MarketA);

        var response = await _api.CreateClient().SendAsync(Delete(Path.GetFileName(file), ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(File.Exists(file));
    }

    // ── another tenant, or a store that is not the caller's ──────────────────

    [Fact]
    public async Task Upload_NamingAnotherTenant_Is403_AndWritesNothing()
    {
        var before = FilesIn(ApiFactory.TenantB, ApiFactory.MarketB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Upload(ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, FilesIn(ApiFactory.TenantB, ApiFactory.MarketB));
    }

    [Fact]
    public async Task Delete_NamingAnotherTenant_Is403_AndLeavesTheFile()
    {
        var victim = Plant(ApiFactory.TenantB, ApiFactory.MarketB);

        var response = await LoginOf(ApiFactory.TenantA).SendAsync(Delete(Path.GetFileName(victim), ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(File.Exists(victim));
    }

    /// <summary>Its own tenant, but a store that belongs to someone else.</summary>
    [Fact]
    public async Task Upload_IntoAnotherTenantsMarket_Is403_AndWritesNothing()
    {
        var before = FilesIn(ApiFactory.TenantA, ApiFactory.MarketB);

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Upload(ApiFactory.TenantA, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, FilesIn(ApiFactory.TenantA, ApiFactory.MarketB));
    }

    [Fact]
    public async Task Upload_IntoAStoreThatDoesNotExist_Is403_AndCreatesNoFolder()
    {
        var market = $"f04-nowhere-{Guid.NewGuid():N}";
        _cleanup.Add(Path.Combine(_apiRoot, "uploads", ApiFactory.TenantA, market));

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Upload(ApiFactory.TenantA, market));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(_apiRoot, "uploads", ApiFactory.TenantA, market)));
    }

    [Fact]
    public async Task Delete_FromAnotherTenantsMarket_Is403_AndLeavesTheFile()
    {
        var victim = Plant(ApiFactory.TenantA, ApiFactory.MarketB); // a folder that should not be reachable with A's key

        var response = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Delete(Path.GetFileName(victim), ApiFactory.TenantA, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.True(File.Exists(victim));
    }

    // ── the owner and the superadmin still work ──────────────────────────────

    [Fact]
    public async Task Upload_ThenDelete_ByTheOwner_Succeeds()
    {
        var upload = await _api.ClientWithKey(ApiFactory.KeyTenantA).SendAsync(Upload(ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        using var json = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
        var url = json.RootElement.GetProperty("urls")[0].GetString()!;
        var name = url[(url.LastIndexOf('/') + 1)..];
        var path = Path.Combine(_apiRoot, "uploads", ApiFactory.TenantA, ApiFactory.MarketA, name);
        _cleanup.Add(path);
        Assert.True(File.Exists(path));

        var delete = await LoginOf(ApiFactory.TenantA).SendAsync(Delete(name, ApiFactory.TenantA, ApiFactory.MarketA));

        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Delete_BySuperAdmin_ReachesAnyTenantsFile()
    {
        var file = Plant(ApiFactory.TenantB, ApiFactory.MarketB);

        var response = await _api.ClientWithJwt(UserRoles.SuperAdmin, tenantId: null)
            .SendAsync(Delete(Path.GetFileName(file), ApiFactory.TenantB, ApiFactory.MarketB));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(File.Exists(file));
    }

    /// <summary>Product images are rendered for anonymous visitors, so reading one stays open.</summary>
    [Fact]
    public async Task Resize_StaysAnonymous()
    {
        var file = Plant(ApiFactory.TenantA, ApiFactory.MarketA);

        var response = await _api.CreateClient().GetAsync(
            $"api/v1/files/resize/{ApiFactory.TenantA}/{ApiFactory.MarketA}/{Path.GetFileName(file)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── names that are paths (controller called directly) ────────────────────

    private FilesController Controller() => new FilesController(new TempEnvironment(_tempRoot), new ConfigurationBuilder().Build())
        .As(TestAuth.Principal(UserRoles.TenantAdmin, ApiFactory.TenantA));

    private string PlantInTemp(string relative)
    {
        var path = Path.Combine(_tempRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    /// <summary>The attack the missing check allowed: own folder, but a file name that walks into another tenant's.</summary>
    [Theory]
    [InlineData("../../tenant-b/market-4/victim.png")]
    [InlineData("..\\..\\tenant-b\\market-4\\victim.png")]
    [InlineData("../market-1/victim.png")]
    public void Delete_WithAFileNameThatIsAPath_IsRefused_AndLeavesTheFile(string fileName)
    {
        PlantInTemp("uploads/tenant-a/market-1/own.png"); // the caller's own folder exists
        var victim = PlantInTemp("uploads/tenant-b/market-4/victim.png");
        PlantInTemp("uploads/tenant-a/market-1/victim.png");

        var result = Controller().DeleteFile(fileName, ApiFactory.TenantA, ApiFactory.MarketA, "tester");

        Assert.IsNotType<NoContentResult>(result);
        Assert.True(File.Exists(victim));
    }

    [Theory]
    [InlineData("../../f04-escape")]
    [InlineData("a/b")]
    [InlineData("..")]
    public async Task Upload_WithAMarketThatIsAPath_IsRefused_AndEscapesNothing(string market)
    {
        var form = new FormFileCollection { new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "files", "x.png") };

        var result = await Controller().UploadFiles(form, ApiFactory.TenantA, market, "tester");

        Assert.IsNotType<OkObjectResult>(result.Result);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "f04-escape")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "uploads", "tenant-a", "x.png")));
    }

    /// <summary>The evidence F45 was filed with: <c>Path.Combine</c> drops everything before an absolute
    /// segment, so a header naming an absolute path chose the folder outright.</summary>
    [Fact]
    public async Task Upload_WithAnAbsolutePathAsTheMarket_IsRefused_AndWritesNothing()
    {
        var absolute = Path.Combine(_tempRoot, "f04-absolute-target");
        var form = new FormFileCollection { new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "files", "x.png") };

        var result = await Controller().UploadFiles(form, ApiFactory.TenantA, absolute, "tester");

        Assert.IsNotType<OkObjectResult>(result.Result);
        Assert.False(Directory.Exists(absolute));
    }

    [Fact]
    public void Delete_WithAnAbsolutePathAsTheFileName_IsRefused_AndLeavesTheFile()
    {
        var victim = PlantInTemp("outside-uploads/victim.png");

        var result = Controller().DeleteFile(victim, ApiFactory.TenantA, ApiFactory.MarketA, "tester");

        Assert.IsNotType<NoContentResult>(result);
        Assert.True(File.Exists(victim));
    }

    /// <summary>Reading is anonymous, so this is the one that matters most: only what is inside
    /// <c>uploads/{tenant}/{market}</c> may ever be served.</summary>
    [Theory]
    [InlineData("tenant-a", "market-1", "../../probe.txt")]
    [InlineData("tenant-a", "market-1", "../../../outside.txt")]
    [InlineData("tenant-a", "..", "market-1/own.png")]
    [InlineData("..", "..", "probe.txt")]
    public async Task Resize_WithANameThatIsAPath_ServesNothing(string tenant, string market, string fileName)
    {
        PlantInTemp("uploads/tenant-a/market-1/own.png"); // so the traversal has real folders to walk through
        PlantInTemp("uploads/probe.txt");
        PlantInTemp("outside.txt");

        var result = await Controller().GetResizedImage(tenant, market, fileName);

        Assert.IsType<NotFoundObjectResult>(result);
    }

    private sealed class TempEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "f04-test";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
