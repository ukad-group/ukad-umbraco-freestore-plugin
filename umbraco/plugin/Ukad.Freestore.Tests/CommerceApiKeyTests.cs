using System.Text.Json;
using Ukad.Freestore.Controllers;
using Ukad.Freestore.Models;
using Ukad.Freestore.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ukad.Freestore.Tests;

/// <summary>
/// The plugin's API key goes straight to the database on save and must never reach the browser (F13).
/// </summary>
public class CommerceApiKeyTests
{
    private const string Secret = "sk_live_plugin_secret_123";
    private const string SavedUrl = "https://api.example.com/api/v1";

    private readonly FakeKeyValueService _keyValues = new();
    private readonly CapturingHandler _handler = new();

    private CommerceSettingsService NewService()
        => new(_keyValues, new FakeHttpClientFactory(_handler), NullLogger<CommerceSettingsService>.Instance);

    private static CommerceSettings Settings(string apiKey, string url = SavedUrl)
        => new() { ApiBaseUrl = url, TenantId = "tenant-a", ApiKey = apiKey };

    // ── Saving ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Server_side_callers_get_the_saved_key()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        var settings = await service.GetSettingsAsync();

        Assert.Equal(Secret, settings!.ApiKey);
    }

    [Fact]
    public async Task Saving_with_an_empty_key_keeps_the_stored_one()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        await service.SaveSettingsAsync(Settings(apiKey: ""));

        Assert.Equal(Secret, (await service.GetSettingsAsync())!.ApiKey);
    }

    [Fact]
    public async Task Saving_a_new_key_replaces_the_stored_one()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        await service.SaveSettingsAsync(Settings("sk_live_replacement_456"));

        Assert.Equal("sk_live_replacement_456", (await service.GetSettingsAsync())!.ApiKey);
    }

    // ── To the browser ──────────────────────────────────────────────────────

    [Fact]
    public async Task Public_settings_say_a_key_is_set_without_containing_it()
    {
        var service = NewService();
        Assert.False((await service.GetPublicSettingsAsync()).ApiKeySet);

        await service.SaveSettingsAsync(Settings(Secret));
        var dto = await service.GetPublicSettingsAsync();

        Assert.True(dto.ApiKeySet);
        Assert.Equal(SavedUrl, dto.ApiBaseUrl);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(dto));
    }

    [Fact]
    public async Task GET_settings_never_contains_the_key()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        var result = Assert.IsType<OkObjectResult>(await new CommerceSettingsApiController(service).GetSettings());

        var json = JsonSerializer.Serialize(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("\"apiKey\"", json); // no field for it at all, not even an empty one
        Assert.Contains("\"apiKeySet\":true", json);
    }

    [Fact]
    public async Task GET_settings_before_anything_is_saved_returns_defaults_and_no_key()
    {
        var result = Assert.IsType<OkObjectResult>(await new CommerceSettingsApiController(NewService()).GetSettings());

        var dto = Assert.IsType<CommerceSettingsDto>(result.Value);
        Assert.False(dto.ApiKeySet);
        Assert.Equal("categoryPage", dto.CategoryPageAlias);
    }

    // ── Test connection ─────────────────────────────────────────────────────

    [Fact]
    public async Task Test_connection_with_a_blank_key_uses_the_stored_key_for_the_saved_url()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        var result = await service.TestConnectionAsync(Settings(apiKey: ""));

        Assert.True(result.Success);
        Assert.Equal(Secret, Assert.Single(_handler.Requests).ApiKey);
    }

    [Theory]
    [InlineData("https://attacker.example.com/api/v1")]
    [InlineData("http://api.example.com/api/v1")]
    public async Task Test_connection_never_sends_the_stored_key_to_a_different_url(string otherUrl)
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        await service.TestConnectionAsync(Settings(apiKey: "", url: otherUrl));

        var request = Assert.Single(_handler.Requests);
        Assert.StartsWith(otherUrl, request.Url.ToString());
        Assert.Null(request.ApiKey);
    }

    [Fact]
    public async Task Test_connection_uses_a_key_typed_into_the_form()
    {
        var service = NewService();
        await service.SaveSettingsAsync(Settings(Secret));

        await service.TestConnectionAsync(Settings("sk_live_typed_789", url: "https://other.example.com/api/v1"));

        Assert.Equal("sk_live_typed_789", Assert.Single(_handler.Requests).ApiKey);
    }
}
