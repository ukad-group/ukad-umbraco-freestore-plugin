using Microsoft.AspNetCore.Mvc;

namespace Freestore.Api.Controllers;

public static class ControllerErrorExtensions
{
    /// <summary>
    /// 404 with the body <c>{ "error": "&lt;resource&gt; not found" }</c> — the one the API-key, tenant-key
    /// and order-status controllers each used to spell out by hand. Same status and same JSON as before; this
    /// only keeps the wording and the shape in one place.
    /// <para>
    /// Not for the controllers whose 404 body is <c>{ "message": … }</c> (Files, TenantInfo) or a bare
    /// <c>NotFound()</c>: those are different responses, and unifying them would change what clients receive.
    /// </para>
    /// </summary>
    public static NotFoundObjectResult NotFoundError(this ControllerBase controller, string resource)
        => controller.NotFound(new { error = $"{resource} not found" });
}
