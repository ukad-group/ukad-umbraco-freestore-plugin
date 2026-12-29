using System.Text.Json;
using Ukad.Freestore.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;

namespace Ukad.Freestore.Services;

/// <summary>
/// Manages eCommerce settings stored in Umbraco's key-value store.
/// The API key goes straight into the database when it is saved and is never returned to the browser
/// (<see cref="GetPublicSettingsAsync"/> only says whether one is set).
/// </summary>
public class CommerceSettingsService : ICommerceSettingsService
{
    private readonly IKeyValueService _keyValueService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CommerceSettingsService> _logger;

    private const string SettingsKeyPrefix = "Freestore.";
    private const string ApiKeyStoreKey = SettingsKeyPrefix + "ApiKey";

    public CommerceSettingsService(
        IKeyValueService keyValueService,
        IHttpClientFactory httpClientFactory,
        ILogger<CommerceSettingsService> logger)
    {
        _keyValueService = keyValueService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<CommerceSettingsDto> GetPublicSettingsAsync()
        => CommerceSettingsDto.From(await GetSettingsAsync() ?? new CommerceSettings());

    public Task<CommerceSettings?> GetSettingsAsync()
    {
        var apiBaseUrl = _keyValueService.GetValue($"{SettingsKeyPrefix}ApiBaseUrl");
        var tenantId = _keyValueService.GetValue($"{SettingsKeyPrefix}TenantId");
        var marketId = _keyValueService.GetValue($"{SettingsKeyPrefix}MarketId");
        var apiKey = _keyValueService.GetValue(ApiKeyStoreKey);

        // Load default aliases with fallback values for backward compatibility
        var categoryPageAlias = _keyValueService.GetValue($"{SettingsKeyPrefix}CategoryPageAlias") ?? "categoryPage";
        var productPageAliases = _keyValueService.GetValue($"{SettingsKeyPrefix}ProductPageAliases") ?? "productPage";
        var categoryIdPropertyAlias = _keyValueService.GetValue($"{SettingsKeyPrefix}CategoryIdPropertyAlias") ?? "categoryId";
        var storeIdPropertyAlias = _keyValueService.GetValue($"{SettingsKeyPrefix}StoreIdPropertyAlias") ?? "storeId";
        var productIdPropertyAlias = _keyValueService.GetValue($"{SettingsKeyPrefix}ProductIdPropertyAlias") ?? "productId";

        // Product image editor config
        var enableFocalPoint = _keyValueService.GetValue($"{SettingsKeyPrefix}EnableFocalPoint");
        var productImageCropJson = _keyValueService.GetValue($"{SettingsKeyPrefix}ProductImageCrop");
        ImageCropPreset? productImageCrop = null;
        if (!string.IsNullOrWhiteSpace(productImageCropJson))
        {
            try { productImageCrop = JsonSerializer.Deserialize<ImageCropPreset>(productImageCropJson); }
            catch (JsonException) { /* ignore malformed stored value */ }
        }

        if (string.IsNullOrEmpty(apiBaseUrl))
        {
            return Task.FromResult<CommerceSettings?>(null);
        }

        return Task.FromResult<CommerceSettings?>(new CommerceSettings
        {
            ApiBaseUrl = apiBaseUrl,
            TenantId = tenantId ?? string.Empty,
            MarketId = marketId ?? string.Empty,
            ApiKey = apiKey ?? string.Empty,
            CategoryPageAlias = categoryPageAlias,
            ProductPageAliases = productPageAliases,
            CategoryIdPropertyAlias = categoryIdPropertyAlias,
            StoreIdPropertyAlias = storeIdPropertyAlias,
            ProductIdPropertyAlias = productIdPropertyAlias,
            // Missing key ⇒ default enabled (backward compatible)
            EnableFocalPoint = enableFocalPoint == null || enableFocalPoint == "true",
            ProductImageCrop = productImageCrop
        });
    }

    public Task SaveSettingsAsync(CommerceSettings settings)
    {
        _keyValueService.SetValue($"{SettingsKeyPrefix}ApiBaseUrl", settings.ApiBaseUrl);
        _keyValueService.SetValue($"{SettingsKeyPrefix}TenantId", settings.TenantId);
        _keyValueService.SetValue($"{SettingsKeyPrefix}MarketId", settings.MarketId);

        // Empty incoming key means "keep the stored one"
        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            _keyValueService.SetValue(ApiKeyStoreKey, settings.ApiKey);
        }

        // Save default aliases
        _keyValueService.SetValue($"{SettingsKeyPrefix}CategoryPageAlias", settings.CategoryPageAlias);
        _keyValueService.SetValue($"{SettingsKeyPrefix}ProductPageAliases", settings.ProductPageAliases);
        _keyValueService.SetValue($"{SettingsKeyPrefix}CategoryIdPropertyAlias", settings.CategoryIdPropertyAlias);
        _keyValueService.SetValue($"{SettingsKeyPrefix}StoreIdPropertyAlias", settings.StoreIdPropertyAlias);
        _keyValueService.SetValue($"{SettingsKeyPrefix}ProductIdPropertyAlias", settings.ProductIdPropertyAlias);

        // Product image editor config
        _keyValueService.SetValue($"{SettingsKeyPrefix}EnableFocalPoint", settings.EnableFocalPoint ? "true" : "false");
        _keyValueService.SetValue($"{SettingsKeyPrefix}ProductImageCrop",
            settings.ProductImageCrop == null ? string.Empty : JsonSerializer.Serialize(settings.ProductImageCrop));

        _logger.LogInformation("Commerce settings saved successfully");

        return Task.CompletedTask;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(CommerceSettings settings)
    {
        // The address comes straight from the request body, so refuse the ones this has no business calling
        var urlError = OutboundRequestGuard.ValidateUrl(settings.ApiBaseUrl);
        if (urlError != null)
        {
            return new ConnectionTestResult { Success = false, Message = urlError };
        }

        try
        {
            var client = _httpClientFactory.CreateClient(OutboundRequestGuard.TestClientName);

            // Build the API URL
            var baseUrl = settings.ApiBaseUrl.TrimEnd('/');
            var tenantUrl = $"{baseUrl}/tenants/{ApiPath.Segment(settings.TenantId)}";

            var request = new HttpRequestMessage(HttpMethod.Get, tenantUrl);

            // Add API key header if provided
            var apiKey = ResolveApiKeyForTest(settings);
            if (!string.IsNullOrEmpty(apiKey))
            {
                request.Headers.Add("X-API-Key", apiKey);
            }

            var response = await client.SendAsync(request);

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync();
                var result = JsonSerializer.Deserialize<TenantInfoResponse>(content, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                var marketName = result?.Markets?.FirstOrDefault()?.Name ?? "Unknown Market";
                return new ConnectionTestResult
                {
                    Success = true,
                    Message = $"Connection successful! Connected to '{result?.TenantName}' - Market: '{marketName}'",
                    TenantName = result?.TenantName,
                    Markets = result?.Markets
                };
            }

            return new ConnectionTestResult
            {
                Success = false,
                Message = $"API returned {(int)response.StatusCode} {response.ReasonPhrase}"
            };
        }
        catch (HttpRequestException ex)
        {
            // The detail goes to the log only: echoing it would tell the caller what is listening where
            _logger.LogWarning(ex, "Failed to connect to Freestore API");
            return new ConnectionTestResult
            {
                Success = false,
                Message = "Could not reach the API. Check the address, the network and that the API is running."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error testing Freestore API connection");
            return new ConnectionTestResult
            {
                Success = false,
                Message = "The connection test failed unexpectedly. See the Umbraco log for details."
            };
        }
    }

    /// <summary>
    /// A key typed into the form wins. A blank one means "test the saved key", but only against the saved
    /// URL: otherwise anyone with backoffice access could point the URL at their own server and have the
    /// stored key sent there.
    /// </summary>
    private string ResolveApiKeyForTest(CommerceSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            return settings.ApiKey;
        }

        var savedUrl = _keyValueService.GetValue($"{SettingsKeyPrefix}ApiBaseUrl");
        return SameBaseUrl(savedUrl, settings.ApiBaseUrl)
            ? _keyValueService.GetValue(ApiKeyStoreKey) ?? string.Empty
            : string.Empty;
    }

    private static bool SameBaseUrl(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a)
           && string.Equals(a.Trim().TrimEnd('/'), b?.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // Response model for tenant info endpoint
    private class TenantInfoResponse
    {
        public string? TenantId { get; set; }
        public string? TenantName { get; set; }
        public List<MarketInfo>? Markets { get; set; }
    }
}
