namespace Freestore.Api.Authentication;

/// <summary>
/// Names of the custom claims the API puts on an authenticated principal. Both authentication paths
/// write them — <see cref="ApiKeyAuthenticationHandler"/> for an API key, AuthController for a
/// backoffice JWT — and authorization code (<see cref="TenantAccess"/>, TenantInfoController) reads
/// them back. One definition, so a rename is a compile error on the other side instead of a silent
/// "nobody is in any tenant" at runtime.
/// </summary>
public static class AppClaims
{
    /// <summary>The tenant the credential is bound to. Absent for a superadmin.</summary>
    public const string TenantId = "TenantId";

    /// <summary>A market the credential is bound to. A JWT carries one claim per assigned market.</summary>
    public const string MarketId = "MarketId";

    /// <summary>API-key principals only: the id of the key that authenticated the request.</summary>
    public const string ApiKeyId = "ApiKeyId";

    /// <summary>API-key principals only: marker for how the caller authenticated.</summary>
    public const string AuthType = "AuthType";

    /// <summary>The <see cref="AuthType"/> value of an API-key principal.</summary>
    public const string AuthTypeApiKey = "ApiKey";
}
