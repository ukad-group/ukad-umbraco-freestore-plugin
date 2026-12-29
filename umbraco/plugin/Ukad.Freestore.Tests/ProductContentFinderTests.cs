using System.Reflection;
using Ukad.Freestore.ContentFinders;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Examine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F34: how <see cref="ProductContentFinder"/> turns <c>/{category path}/{product}</c> into the category page
/// plus the product. Umbraco's routing, content cache and the API are faked; the site is a few nodes with routes.
/// The single-segment branch (<c>/prod-3</c>) is covered only up to where it walks the content tree, which
/// Umbraco's navigation services do and a unit test can't stand in for.
/// </summary>
[Collection(StaticServiceProviderCollection.Name)]
public class ProductContentFinderTests
{
    private readonly FakeSite _site = new();
    private readonly Dictionary<string, Product> _productsById = new();
    private readonly Dictionary<(string CategoryId, string Slug, string? MarketId), Product> _productsBySlug = new();
    private readonly List<object?[]> _slugLookups = new();
    private readonly List<string> _idLookups = new();
    private CommerceSettings _settings = new();
    private bool _hasUmbracoContext = true;

    public ProductContentFinderTests()
    {
        StaticServiceProviderCollection.UseParents(_site.ParentOf);
    }

    [Fact]
    public void Product_id_under_a_category_page_routes_to_that_page_with_the_product()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        var electronics = _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _productsById["prod-1"] = Product("prod-1");

        var (found, request, http) = Find("/electronics/prod-1");

        Assert.True(found);
        Assert.Same(electronics, request.Content);
        Assert.Equal("prod-1", ((Product)http.Items["ProductData"]!).Id);
        Assert.Equal(true, http.Items["IsProductPage"]);
        Assert.Equal("prod-1", http.Items["ProductSlug"]);
        Assert.Equal("market-1", http.Items["StoreId"]);
    }

    [Fact]
    public void A_slug_is_looked_up_in_the_category_and_store_when_it_is_not_an_id()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _productsBySlug[("cat-1", "smart-watch-pro", "market-1")] = Product("prod-2");

        var (found, _, http) = Find("/electronics/smart-watch-pro");

        Assert.True(found);
        Assert.Equal("prod-2", ((Product)http.Items["ProductData"]!).Id);
        Assert.Equal(["smart-watch-pro"], _idLookups);
        Assert.Equal(["cat-1", "smart-watch-pro", "market-1"], Assert.Single(_slugLookups));
    }

    [Fact]
    public void Nested_category_pages_route_by_their_full_path()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        var electronics = _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        var watches = _site.Add("/electronics/watches", "categoryPage", new() { ["categoryId"] = "cat-1-1-1" }, electronics);
        _productsBySlug[("cat-1-1-1", "smart-watch-pro", "market-1")] = Product("prod-2");

        var (found, request, _) = Find("/electronics/watches/smart-watch-pro");

        Assert.True(found);
        Assert.Same(watches, request.Content);
    }

    [Fact]
    public void The_store_is_the_nearest_one_up_the_tree()
    {
        var downtown = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        var airport = _site.Add("/airport", "storeRoot", new() { ["storeId"] = "market-2" }, downtown);
        _site.Add("/airport/electronics", "categoryPage", new() { ["categoryId"] = "cat-9" }, airport);
        _productsBySlug[("cat-9", "travel-adapter", "market-2")] = Product("prod-9");

        var (found, _, http) = Find("/airport/electronics/travel-adapter");

        Assert.True(found);
        Assert.Equal("market-2", http.Items["StoreId"]);
        Assert.Equal("market-2", Assert.Single(_slugLookups)[2]);
    }

    [Fact]
    public void The_same_slug_in_two_stores_is_not_mixed_up_by_the_cache()
    {
        var root = _site.Add("/", "home", new());
        var downtown = _site.Add("/downtown", "storeRoot", new() { ["storeId"] = "market-1" }, root);
        var airport = _site.Add("/airport", "storeRoot", new() { ["storeId"] = "market-2" }, root);
        _site.Add("/downtown/mugs", "categoryPage", new() { ["categoryId"] = "cat-mugs" }, downtown);
        _site.Add("/airport/mugs", "categoryPage", new() { ["categoryId"] = "cat-mugs" }, airport);
        _productsBySlug[("cat-mugs", "blue-mug", "market-1")] = Product("prod-downtown");
        _productsBySlug[("cat-mugs", "blue-mug", "market-2")] = Product("prod-airport");
        var finder = CreateFinder(); // one finder, one cache, as in the running site

        var (_, _, downtownHttp) = Find("/downtown/mugs/blue-mug", finder);
        var (_, _, airportHttp) = Find("/airport/mugs/blue-mug", finder);

        Assert.Equal("prod-downtown", ((Product)downtownHttp.Items["ProductData"]!).Id);
        Assert.Equal("prod-airport", ((Product)airportHttp.Items["ProductData"]!).Id);
    }

    [Fact]
    public void A_percent_encoded_slug_is_decoded_before_the_lookup()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/kitchen", "categoryPage", new() { ["categoryId"] = "cat-k" }, store);
        _productsBySlug[("cat-k", "café-mug", "market-1")] = Product("prod-cafe");

        var (found, _, _) = Find("/kitchen/caf%C3%A9-mug");

        Assert.True(found);
        Assert.Equal("café-mug", Assert.Single(_slugLookups)[1]);
    }

    [Fact]
    public void The_aliases_from_the_settings_are_used()
    {
        _settings = new CommerceSettings
        {
            CategoryPageAlias = "shopCategory",
            CategoryIdPropertyAlias = "catalogCategory",
            StoreIdPropertyAlias = "shop",
        };
        var store = _site.Add("/", "shopHome", new() { ["shop"] = "market-3" });
        var category = _site.Add("/books", "shopCategory", new() { ["catalogCategory"] = "cat-5" }, store);
        _productsBySlug[("cat-5", "atlas", "market-3")] = Product("prod-12");

        var (found, request, _) = Find("/books/atlas");

        Assert.True(found);
        Assert.Same(category, request.Content);
    }

    [Fact]
    public void A_category_listing_url_is_left_to_Umbraco()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        var electronics = _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _site.Add("/electronics/watches", "categoryPage", new() { ["categoryId"] = "cat-1-1-1" }, electronics);

        var (found, request, _) = Find("/electronics/watches");

        Assert.False(found);
        Assert.Null(request.Content);
        Assert.Empty(_idLookups);
    }

    [Theory]
    [InlineData("productPage", "/electronics/smart-watch-pro")]  // a Product Page named after its product
    [InlineData("productPage", "/electronics/smart-watch-pro/")]
    [InlineData("textPage", "/electronics/prod-1")]              // any page, even one whose segment is a product id
    public void A_page_at_the_url_wins_over_a_product_with_that_slug_or_id(string alias, string path)
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        var electronics = _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _site.Add(path.TrimEnd('/'), alias, new(), electronics);
        _productsById["prod-1"] = Product("prod-1");
        _productsBySlug[("cat-1", "smart-watch-pro", "market-1")] = Product("prod-2");

        var (found, request, http) = Find(path);

        Assert.False(found);
        Assert.Null(request.Content);
        Assert.False(http.Items.ContainsKey("ProductData"));
        Assert.Empty(_idLookups);
        Assert.Empty(_slugLookups);
    }

    [Fact]
    public void A_single_segment_url_that_is_a_page_is_left_to_Umbraco_without_asking_the_api()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _site.Add("/prod-3", "landingPage", new(), store);
        _productsById["prod-3"] = Product("prod-3");

        Assert.False(Find("/electronics/").Found);
        Assert.False(Find("/prod-3").Found);
        Assert.Empty(_idLookups);
    }

    [Fact]
    public void An_inactive_product_has_no_page()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _productsById["prod-draft"] = Product("prod-draft", status: "draft");

        var (found, request, http) = Find("/electronics/prod-draft");

        Assert.False(found);
        Assert.Null(request.Content);
        Assert.False(http.Items.ContainsKey("ProductData"));
    }

    [Fact]
    public void An_unknown_product_is_left_to_Umbraco()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);

        var (found, request, _) = Find("/electronics/no-such-thing");

        Assert.False(found);
        Assert.Null(request.Content);
    }

    [Fact]
    public void A_page_under_something_other_than_a_category_page_is_left_to_Umbraco()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/about", "textPage", new(), store);

        var (found, _, _) = Find("/about/team");

        Assert.False(found);
        Assert.Empty(_idLookups);
    }

    [Fact]
    public void A_category_page_without_a_category_is_left_to_Umbraco()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/sale", "categoryPage", new(), store);

        var (found, _, _) = Find("/sale/prod-1");

        Assert.False(found);
        Assert.Empty(_idLookups);
    }

    [Fact]
    public void Without_an_Umbraco_context_nothing_is_routed()
    {
        var store = _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        _site.Add("/electronics", "categoryPage", new() { ["categoryId"] = "cat-1" }, store);
        _productsById["prod-1"] = Product("prod-1");
        _hasUmbracoContext = false;

        var (found, _, _) = Find("/electronics/prod-1");

        Assert.False(found);
    }

    [Theory]
    [InlineData("prod-9", null)]       // no such product
    [InlineData("prod-draft", "draft")] // F07: only active products have a page
    public void A_single_segment_url_that_is_not_an_active_product_is_left_to_Umbraco(string id, string? status)
    {
        _site.Add("/", "storeRoot", new() { ["storeId"] = "market-1" });
        if (status != null)
            _productsById[id] = Product(id, status);

        var (found, request, _) = Find("/" + id);

        Assert.False(found);
        Assert.Null(request.Content);
    }

    [Fact]
    public void A_single_segment_product_url_with_no_content_to_search_from_is_left_to_Umbraco()
    {
        // None of "/", "/shop", "/products", "/store" resolves, so there is no tree to look for a category page in.
        _productsById["prod-3"] = Product("prod-3");

        var (found, request, _) = Find("/prod-3");

        Assert.False(found);
        Assert.Null(request.Content);
    }

    private static Product Product(string id, string status = "active") => new() { Id = id, Name = id, Status = status };

    private (bool Found, FakeRequest Request, HttpContext Http) Find(string path, ProductContentFinder? finder = null)
    {
        var http = new DefaultHttpContext();
        _httpContextAccessor.HttpContext = http;
        var request = new FakeRequest(new Uri("https://shop.example" + path));
        var found = (finder ?? CreateFinder()).TryFindContent(request.Builder).GetAwaiter().GetResult();
        return (found, request, http);
    }

    private readonly HttpContextAccessor _httpContextAccessor = new();

    private ProductContentFinder CreateFinder()
    {
        var (settingsService, settingsStub) = Stub.Of<ICommerceSettingsService>();
        settingsStub.Handlers[nameof(ICommerceSettingsService.GetSettingsAsync)] = _ => Task.FromResult<CommerceSettings?>(_settings);

        var (apiClient, apiStub) = Stub.Of<ICommerceApiClient>();
        apiStub.Handlers[nameof(ICommerceApiClient.GetProductAsync)] = args =>
        {
            _idLookups.Add((string)args[0]!);
            return Task.FromResult(_productsById.GetValueOrDefault((string)args[0]!));
        };
        apiStub.Handlers[nameof(ICommerceApiClient.GetProductBySlugAsync)] = args =>
        {
            _slugLookups.Add(args);
            return Task.FromResult(_productsBySlug.GetValueOrDefault(((string)args[0]!, (string)args[1]!, (string?)args[2])));
        };

        var services = new ServiceCollection()
            .AddSingleton(settingsService)
            .AddSingleton(apiClient)
            .BuildServiceProvider();

        var (contextAccessor, contextStub) = Stub.Of<IUmbracoContextAccessor>();
        contextStub.Handlers[nameof(IUmbracoContextAccessor.TryGetUmbracoContext)] = args =>
        {
            args[0] = _hasUmbracoContext ? _site.UmbracoContext : null;
            return _hasUmbracoContext;
        };

        return new ProductContentFinder(
            contextAccessor,
            _site.DocumentUrlService,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ProductContentFinder>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            _httpContextAccessor);
    }

    /// <summary>A request builder that remembers the page it was routed to.</summary>
    private sealed class FakeRequest
    {
        public IPublishedRequestBuilder Builder { get; }
        public IPublishedContent? Content { get; private set; }

        public FakeRequest(Uri uri)
        {
            var (builder, stub) = Stub.Of<IPublishedRequestBuilder>();
            stub.Handlers["get_Uri"] = _ => uri;
            stub.Handlers[nameof(IPublishedRequestBuilder.SetPublishedContent)] = args =>
            {
                Content = (IPublishedContent?)args[0];
                return builder;
            };
            Builder = builder;
        }
    }

    /// <summary>Published nodes with routes and parents, and the Umbraco services that read them.</summary>
    private sealed class FakeSite
    {
        private readonly Dictionary<string, Guid> _routes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, IPublishedContent> _nodes = new();
        private readonly Dictionary<IPublishedContent, IPublishedContent> _parents = new();

        public IUmbracoContext UmbracoContext { get; }
        public IDocumentUrlService DocumentUrlService { get; }

        public FakeSite()
        {
            var (cache, cacheStub) = Stub.Of<IPublishedContentCache>();
            cacheStub.Handlers[nameof(IPublishedCache.GetById)] = args =>
                args.OfType<Guid>().Select(k => _nodes.GetValueOrDefault(k)).FirstOrDefault();

            var (context, contextStub) = Stub.Of<IUmbracoContext>();
            contextStub.Handlers["get_Content"] = _ => cache;
            UmbracoContext = context;

            var (urls, urlStub) = Stub.Of<IDocumentUrlService>();
            urlStub.Handlers[nameof(IDocumentUrlService.GetDocumentKeyByRoute)] = args =>
                _routes.TryGetValue((string)args[0]!, out var key) ? key : (Guid?)null;
            DocumentUrlService = urls;
        }

        public IPublishedContent Add(string route, string alias, Dictionary<string, string> values, IPublishedContent? parent = null)
        {
            var key = Guid.NewGuid();

            var (contentType, typeStub) = Stub.Of<IPublishedContentType>();
            typeStub.Handlers["get_Alias"] = _ => alias;

            var (node, nodeStub) = Stub.Of<IPublishedContent>();
            nodeStub.Handlers["get_Key"] = _ => key;
            nodeStub.Handlers["get_Name"] = _ => route;
            nodeStub.Handlers["get_ContentType"] = _ => contentType;
            nodeStub.Handlers[nameof(IPublishedContent.GetProperty)] = args =>
                values.TryGetValue((string)args[0]!, out var value) ? Property((string)args[0]!, value) : null;

            _routes[route] = key;
            _nodes[key] = node;
            if (parent != null)
                _parents[node] = parent;
            return node;
        }

        public IPublishedContent? ParentOf(IPublishedContent node) => _parents.GetValueOrDefault(node);

        private static IPublishedProperty Property(string alias, string value)
        {
            var (property, stub) = Stub.Of<IPublishedProperty>();
            stub.Handlers["get_Alias"] = _ => alias;
            stub.Handlers[nameof(IPublishedProperty.HasValue)] = _ => !string.IsNullOrEmpty(value);
            stub.Handlers[nameof(IPublishedProperty.GetValue)] = _ => value;
            return property;
        }
    }
}

/// <summary>
/// Stands in for Umbraco's value fallback: honours <see cref="Fallback.ToAncestors"/> by walking the fake
/// site's parents, and nothing else. A lookup that doesn't ask for ancestors gets no fallback value.
/// </summary>
internal sealed class AncestorFallback : IPublishedValueFallback
{
    public Func<IPublishedContent, IPublishedContent?> ParentOf { get; set; } = _ => null;

    public bool TryGetValue<T>(IPublishedContent content, string alias, string? culture, string? segment,
        Fallback fallback, T? defaultValue, out T? value, out IPublishedProperty? noValueProperty)
    {
        noValueProperty = null;
        value = defaultValue;
        if (!fallback.Contains(Fallback.Ancestors))
            return false;

        for (var node = ParentOf(content); node != null; node = ParentOf(node))
        {
            var property = node.GetProperty(alias);
            if (property != null && property.HasValue(culture, segment) && property.GetValue(culture, segment) is T found)
            {
                value = found;
                return true;
            }
        }
        return false;
    }

    public bool TryGetValue(IPublishedContent content, string alias, string? culture, string? segment,
        Fallback fallback, object? defaultValue, out object? value, out IPublishedProperty? noValueProperty)
        => TryGetValue<object>(content, alias, culture, segment, fallback, defaultValue, out value, out noValueProperty);

    public bool TryGetValue(IPublishedProperty property, string? culture, string? segment, Fallback fallback,
        object? defaultValue, out object? value)
    {
        value = defaultValue;
        return false;
    }

    public bool TryGetValue<T>(IPublishedProperty property, string? culture, string? segment, Fallback fallback,
        T? defaultValue, out T? value)
    {
        value = defaultValue;
        return false;
    }

    public bool TryGetValue(IPublishedElement content, string alias, string? culture, string? segment,
        Fallback fallback, object? defaultValue, out object? value)
    {
        value = defaultValue;
        return false;
    }

    public bool TryGetValue<T>(IPublishedElement content, string alias, string? culture, string? segment,
        Fallback fallback, T? defaultValue, out T? value)
    {
        value = defaultValue;
        return false;
    }
}

/// <summary>
/// Umbraco's friendly extensions (<c>Value()</c>, <c>Root()</c>, ...) take their services from
/// <see cref="StaticServiceProvider"/> once, in a static initializer, and keep them for the life of the process.
/// So the provider is installed once, with inert stubs for everything but the value fallback, and each test
/// points that fallback at its own site. Tests that use it share this collection and never run in parallel.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StaticServiceProviderCollection
{
    public const string Name = "Umbraco StaticServiceProvider";

    private static readonly AncestorFallback Fallback = new();
    private static readonly Lazy<bool> Installed = new(Install);

    public static void UseParents(Func<IPublishedContent, IPublishedContent?> parentOf)
    {
        _ = Installed.Value;
        Fallback.ParentOf = parentOf;
    }

    private static bool Install()
    {
        var services = new ServiceCollection()
            .AddSingleton<IPublishedValueFallback>(Fallback)
            .AddSingleton(Options.Create(new WebRoutingSettings()));

        // What the friendly extensions resolve up front; the finder's code paths under test use none of them.
        foreach (var type in new[]
                 {
                     typeof(IVariationContextAccessor), typeof(IDomainCache), typeof(IPublishedContentCache),
                     typeof(IDocumentNavigationQueryService), typeof(IMediaNavigationQueryService),
                     typeof(IPublishedModelFactory), typeof(IPublishedUrlProvider), typeof(IUserService),
                     typeof(IUmbracoContextAccessor), typeof(ISiteDomainMapper), typeof(IExamineManager),
                     typeof(IFileService), typeof(IContentTypeService), typeof(IMediaTypeService),
                     typeof(IMemberTypeService),
                 })
        {
            services.AddSingleton(type, DispatchProxy.Create(type, typeof(StubProxy)));
        }

        StaticServiceProvider.Instance = services.BuildServiceProvider();
        return true;
    }
}
