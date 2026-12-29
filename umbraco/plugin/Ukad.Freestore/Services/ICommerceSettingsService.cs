using Ukad.Freestore.Models;

namespace Ukad.Freestore.Services;

/// <summary>
/// Service for managing eCommerce connection settings
/// </summary>
public interface ICommerceSettingsService
{
    /// <summary>
    /// Gets the current commerce settings, including the API key — for server-side calls only,
    /// never for an API response (use <see cref="GetPublicSettingsAsync"/>).
    /// </summary>
    Task<CommerceSettings?> GetSettingsAsync();

    /// <summary>
    /// Gets the settings as shown in the backoffice: everything except the API key, plus whether one is stored
    /// </summary>
    Task<CommerceSettingsDto> GetPublicSettingsAsync();

    /// <summary>
    /// Saves commerce settings to the database. An empty <see cref="CommerceSettings.ApiKey"/>
    /// keeps the stored one.
    /// </summary>
    Task SaveSettingsAsync(CommerceSettings settings);

    /// <summary>
    /// Tests the connection to the Freestore API. A blank API key falls back to the stored one, but
    /// only when the URL is the saved one.
    /// </summary>
    Task<ConnectionTestResult> TestConnectionAsync(CommerceSettings settings);
}

public class ConnectionTestResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public string? TenantName { get; set; }
    public List<MarketInfo>? Markets { get; set; }
}

public class MarketInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CartOrderStatus { get; set; } = "new";
    // Market currency (ISO 4217) from the API's tenant/markets payload — drives admin price formatting.
    public string Currency { get; set; } = string.Empty;
}
