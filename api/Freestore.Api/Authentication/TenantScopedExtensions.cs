using System.Security.Claims;

namespace Freestore.Api.Authentication;

public static class TenantScopedExtensions
{
    /// <summary>
    /// The entity, if the caller may touch its tenant; null when there is no entity <i>or</i> it belongs
    /// to someone else. The two are deliberately the same answer — callers respond 404 to both, so an id
    /// can't be probed to learn whether another tenant has it.
    /// <para>
    /// This is only the glue between a lookup and <see cref="TenantAccess"/>: it knows neither the store
    /// nor the entity type, and the rule itself stays in <see cref="TenantAccess.CanAccess"/>. Look the
    /// entity up in the controller, then pass it through here before using it:
    /// <c>var market = _store.GetMarket(id).OnlyIfAccessibleBy(User, m =&gt; m.TenantId);</c>
    /// </para>
    /// </summary>
    public static T? OnlyIfAccessibleBy<T>(this T? entity, ClaimsPrincipal? user, Func<T, string> tenantOf)
        where T : class
        => entity != null && TenantAccess.CanAccess(user, tenantOf(entity)) ? entity : null;
}
