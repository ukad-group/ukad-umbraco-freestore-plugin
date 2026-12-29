using System.Security.Claims;
using Freestore.Api.Authentication;
using Freestore.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Freestore.Api.Tests;

/// <summary>
/// Gives a controller that a test news up directly the caller it would have behind the real
/// pipeline. Endpoints that check the caller's tenant read <c>ControllerBase.User</c>, which is null
/// without an HttpContext — and a missing caller must not pass, so tests state who is calling.
/// </summary>
internal static class TestAuth
{
    public static ClaimsPrincipal Principal(string? role = null, string? tenantId = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "test-caller") };
        if (role != null) claims.Add(new Claim(ClaimTypes.Role, role));
        if (tenantId != null) claims.Add(new Claim(AppClaims.TenantId, tenantId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));
    }

    public static T As<T>(this T controller, ClaimsPrincipal user) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };
        return controller;
    }

    /// <summary>For tests about what an endpoint does, not who may call it.</summary>
    public static T AsSuperAdmin<T>(this T controller) where T : ControllerBase
        => controller.As(Principal(UserRoles.SuperAdmin));
}
