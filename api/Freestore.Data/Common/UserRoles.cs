namespace Freestore.Data.Common;

/// <summary>
/// The values <see cref="Entities.User.Role"/> can hold. They are persisted in the Users table and
/// issued as the role claim of every backoffice JWT, so they are data, not configuration: renaming one
/// means a migration, not a settings change. Declared once so the seeder that writes them and the
/// authorization code that reads them cannot drift apart.
/// </summary>
public static class UserRoles
{
    /// <summary>Every tenant, every market. Carries no tenant claim.</summary>
    public const string SuperAdmin = "SUPERADMIN";

    /// <summary>Every market of one tenant.</summary>
    public const string TenantAdmin = "TENANT_ADMIN";

    /// <summary>Assigned markets of one tenant only.</summary>
    public const string TenantUser = "TENANT_USER";
}
