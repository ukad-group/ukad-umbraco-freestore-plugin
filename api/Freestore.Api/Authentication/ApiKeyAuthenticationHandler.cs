using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Freestore.Data;
using Freestore.Data.Entities;

namespace Freestore.Api.Authentication;

/// <summary>
/// Authenticates the <c>X-API-Key</c> header and creates the claims principal.
/// <para>
/// Keys are stored as a SHA-256 hash (<see cref="DataStore.HashApiKey"/>), so a request is one indexed
/// lookup of the presented key's hash, not a scan of every key. A generated key carries 256 random bits, which
/// is why a fast, unsalted hash is the right storage: there is nothing to brute-force, and a salt would only
/// stop the hash from being something the database can look up.
/// </para>
/// </summary>
public class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>
    /// <c>LastUsedAt</c> is bookkeeping for the admin UI ("last used"), not an audit trail, so it is refreshed at
    /// most this often instead of with a write on every request.
    /// </summary>
    internal static readonly TimeSpan LastUsedGranularity = TimeSpan.FromMinutes(5);

    private readonly FreestoreDbContext _context;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        FreestoreDbContext context)
        : base(options, logger, encoder)
    {
        _context = context;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Check if X-API-Key header exists
        if (!Request.Headers.ContainsKey("X-API-Key"))
        {
            return AuthenticateResult.NoResult();
        }

        string apiKey = Request.Headers["X-API-Key"].ToString();

        if (string.IsNullOrEmpty(apiKey))
        {
            return AuthenticateResult.NoResult();
        }

        var providedHash = DataStore.HashApiKey(apiKey);
        var now = DateTime.UtcNow;

        // One indexed lookup by hash. A revoked or expired key simply isn't found.
        var validKey = await _context.ApiKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.KeyHash == providedHash
                                      && k.Status == "active"
                                      && (k.ExpiresAt == null || k.ExpiresAt > now));

        // The lookup already matched on the hash; comparing again in constant time is defence in depth, so the
        // decision does not depend on how the database happens to compare strings.
        if (validKey == null || !HashesMatch(validKey.KeyHash, providedHash))
        {
            return AuthenticateResult.Fail("Invalid API key");
        }

        await RecordUseAsync(validKey, now);

        // Create claims identity with API key information
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, validKey.Id),
            new Claim(ClaimTypes.Name, validKey.Name),
            new Claim(AppClaims.AuthType, AppClaims.AuthTypeApiKey),
            new Claim(AppClaims.TenantId, validKey.TenantId),
            new Claim(AppClaims.MarketId, validKey.MarketId),
            new Claim(AppClaims.ApiKeyId, validKey.Id)
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }

    private static bool HashesMatch(string storedHash, string providedHash)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(storedHash),
            Encoding.ASCII.GetBytes(providedHash));

    /// <summary>
    /// Refreshes <c>LastUsedAt</c> when it is older than <see cref="LastUsedGranularity"/>, as a targeted update of
    /// that one column. Best effort: bookkeeping must never turn a valid key into a failed request, and SQLite
    /// allows a single writer.
    /// </summary>
    private async Task RecordUseAsync(ApiKey key, DateTime now)
    {
        if (key.LastUsedAt is { } lastUsed && now - lastUsed < LastUsedGranularity)
        {
            return;
        }

        try
        {
            await _context.ApiKeys
                .Where(k => k.Id == key.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Could not record the last use of API key {KeyId}", key.Id);
        }
    }
}

/// <summary>
/// Authentication scheme constants
/// </summary>
public static class ApiKeyAuthenticationDefaults
{
    public const string AuthenticationScheme = "ApiKey";
}
