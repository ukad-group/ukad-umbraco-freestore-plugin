using Ukad.Freestore.Models;
using Ukad.Freestore.Security;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Api.Management.Controllers;
using Umbraco.Cms.Web.Common.Authorization;

namespace Ukad.Freestore.Controllers;

/// <summary>
/// API controller for managing eCommerce settings in the backoffice
/// </summary>
[ApiController]
[MapToApi("freestore")]
[Route("umbraco/management/api/freestore")]
[Authorize(Policy = AuthorizationPolicies.BackOfficeAccess)]
public class CommerceSettingsApiController : ManagementApiControllerBase
{
    private readonly ICommerceSettingsService _settingsService;

    public CommerceSettingsApiController(ICommerceSettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>
    /// Gets the current commerce settings. The API key is never returned, only whether one is stored.
    /// </summary>
    [HttpGet("settings")]
    [Authorize(Policy = CommerceAccess.BackOffice)]
    [ProducesResponseType(typeof(CommerceSettingsDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSettings()
        => Ok(await _settingsService.GetPublicSettingsAsync());

    /// <summary>
    /// Saves commerce settings. An empty API key keeps the stored one.
    /// </summary>
    [HttpPost("settings")]
    [Authorize(Policy = CommerceAccess.Admin)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveSettings([FromBody] CommerceSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
        {
            return BadRequest("API Base URL is required");
        }

        var urlError = OutboundRequestGuard.ValidateUrl(settings.ApiBaseUrl);
        if (urlError != null)
        {
            return BadRequest(urlError);
        }

        await _settingsService.SaveSettingsAsync(settings);
        return Ok(new { message = "Settings saved successfully" });
    }

    /// <summary>
    /// Tests the connection to the Freestore API
    /// </summary>
    [HttpPost("settings/test")]
    [Authorize(Policy = CommerceAccess.Admin)]
    [ProducesResponseType(typeof(ConnectionTestResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> TestConnection([FromBody] CommerceSettings settings)
    {
        var result = await _settingsService.TestConnectionAsync(settings);
        return Ok(result);
    }

    /// <summary>
    /// Gets just the default aliases (lightweight endpoint for frontend consumption)
    /// </summary>
    [HttpGet("settings/defaults")]
    [Authorize(Policy = CommerceAccess.BackOffice)]
    [ProducesResponseType(typeof(DefaultAliasesDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDefaultAliases()
    {
        var settings = await _settingsService.GetSettingsAsync();

        // Return defaults even if full settings not configured
        return Ok(new DefaultAliasesDto
        {
            CategoryPageAlias = settings?.CategoryPageAlias ?? "categoryPage",
            ProductPageAliases = settings?.ProductPageAliasList ?? new[] { "productPage" },
            CategoryIdPropertyAlias = settings?.CategoryIdPropertyAlias ?? "categoryId",
            StoreIdPropertyAlias = settings?.StoreIdPropertyAlias ?? "storeId",
            ProductIdPropertyAlias = settings?.ProductIdPropertyAlias ?? "productId",
            EnableFocalPoint = settings?.EnableFocalPoint ?? true,
            ProductImageCrop = settings?.ProductImageCrop
        });
    }
}

/// <summary>
/// DTO for default aliases + product-image editor config (lightweight, consumed by the workspace view)
/// </summary>
public class DefaultAliasesDto
{
    public string CategoryPageAlias { get; set; } = string.Empty;
    public string[] ProductPageAliases { get; set; } = Array.Empty<string>();
    public string CategoryIdPropertyAlias { get; set; } = string.Empty;
    public string StoreIdPropertyAlias { get; set; } = string.Empty;
    public string ProductIdPropertyAlias { get; set; } = string.Empty;
    public bool EnableFocalPoint { get; set; } = true;
    public ImageCropPreset? ProductImageCrop { get; set; }
}
