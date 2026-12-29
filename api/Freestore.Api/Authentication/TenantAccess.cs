using System.Security.Claims;
using Freestore.Data.Common;

namespace Freestore.Api.Authentication;

/// <summary>
/// Whether the authenticated caller may touch a tenant's data. One rule for both kinds of caller,
/// because both carry the same claim: an API key's <see cref="AppClaims.TenantId"/> comes from the key
/// (<see cref="ApiKeyAuthenticationHandler"/>), a backoffice user's from their account (AuthController).
/// <para>
/// Fails closed: a caller that is not a superadmin and carries no tenant has access to nothing, rather
/// than to everything. The tenant is deliberately the whole boundary — not the market — because one
/// key legitimately drives several stores of its tenant (multi-store Umbraco); see the API key model
/// decision (D03).
/// </para>
/// <para>
/// Only meaningful for an endpoint that authenticates the caller (<c>[Authorize]</c> or a policy). On an
/// anonymous endpoint the principal is empty, so nothing here can tell who is asking.
/// </para>
/// </summary>
public static class TenantAccess
{
    public static bool IsSuperAdmin(ClaimsPrincipal? user) => user?.IsInRole(UserRoles.SuperAdmin) == true;

    /// <summary>The tenant the caller is bound to, or null when the credential names none.</summary>
    public static string? TenantOf(ClaimsPrincipal? user)
    {
        var tenant = user?.FindFirst(AppClaims.TenantId)?.Value;
        return string.IsNullOrEmpty(tenant) ? null : tenant;
    }

    /// <summary>May the caller read or change data that belongs to <paramref name="tenantId"/>?</summary>
    public static bool CanAccess(ClaimsPrincipal? user, string tenantId)
        => IsSuperAdmin(user) || (TenantOf(user) is { } own && own == tenantId);

    /// <summary>
    /// Settles which tenant a list request may cover, given the tenant the client asked for (header or
    /// query; null/empty when it didn't).
    /// <list type="bullet">
    /// <item>A superadmin chooses freely: the requested tenant, or null for all of them.</item>
    /// <item>Anyone else is pinned to their own tenant. Not asking for one is fine; asking for a
    /// different one is refused (<c>false</c>) rather than quietly answered with their own data.</item>
    /// <item>A caller bound to no tenant who isn't a superadmin is refused.</item>
    /// </list>
    /// The tenant used to come only from what the client sent, so leaving it off listed every tenant.
    /// </summary>
    public static bool TryResolveTenant(ClaimsPrincipal? user, string? requested, out string? tenantId)
    {
        if (IsSuperAdmin(user))
        {
            tenantId = string.IsNullOrEmpty(requested) ? null : requested;
            return true;
        }

        var own = TenantOf(user);
        if (own == null || (!string.IsNullOrEmpty(requested) && requested != own))
        {
            tenantId = null;
            return false;
        }

        tenantId = own;
        return true;
    }
}
