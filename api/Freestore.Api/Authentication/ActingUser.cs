using System.Security.Claims;

namespace Freestore.Api.Authentication;

/// <summary>
/// Who an audit trail (a product version's author, a restore note) should name for this request.
/// <para>
/// A <b>login</b> is named by its own account, from the claims of its token. The browser also sends an
/// <c>X-User-ID</c> header and a body can carry a <c>VersionCreatedBy</c>, but both are only what the client
/// says, so for a login they are ignored: otherwise any admin could write anyone's name into the history.
/// </para>
/// <para>
/// An <b>API key</b> is a trusted server-side integration, and the Umbraco plugin uses that to name the
/// backoffice user it acts for. The key, not a browser, vouches for the name, so for a key the name it asserts
/// is kept (the header, else the body of a create), falling back to <see cref="System"/>.
/// </para>
/// Like <see cref="TenantAccess"/> this only reads claims, and only means something on an endpoint that
/// authenticates the caller: an anonymous caller is <see cref="System"/> whatever it sends.
/// </summary>
public static class ActingUser
{
    /// <summary>Recorded when nobody can be named.</summary>
    public const string System = "system";

    /// <summary>The name is stored with every version and returned in lists, so a client cannot make it huge.</summary>
    public const int MaxLength = 256;

    /// <param name="user">The authenticated caller.</param>
    /// <param name="header">The <c>X-User-ID</c> header, as sent. Used for API keys only.</param>
    /// <param name="body">A name carried in a create body. Used for API keys only, after the header.</param>
    public static string Resolve(ClaimsPrincipal? user, string? header, string? body = null)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return System;
        }

        if (user.FindFirst(AppClaims.AuthType)?.Value == AppClaims.AuthTypeApiKey)
        {
            return Clean(header) ?? Clean(body) ?? System;
        }

        // A login: its own email (what the history has always shown), else its account id
        return Clean(user.FindFirst(ClaimTypes.Email)?.Value)
            ?? Clean(user.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            ?? System;
    }

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length <= MaxLength ? trimmed : trimmed[..MaxLength];
    }
}
