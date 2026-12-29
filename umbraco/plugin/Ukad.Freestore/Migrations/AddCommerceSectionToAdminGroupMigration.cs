using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Migrations;
using UmbConstants = Umbraco.Cms.Core.Constants;

namespace Ukad.Freestore.Migrations;

public class AddCommerceSectionToAdminGroupMigration : AsyncMigrationBase
{
    public const string MigrationKey = "freestore-add-section-to-admin-v1";
    public const string SectionAlias = "freestore.section";

    private readonly IUserGroupService _userGroupService;
    private readonly ICoreScopeProvider _scopeProvider;

    public AddCommerceSectionToAdminGroupMigration(
        IMigrationContext context,
        IUserGroupService userGroupService,
        ICoreScopeProvider scopeProvider)
        : base(context)
    {
        _userGroupService = userGroupService;
        _scopeProvider = scopeProvider;
    }

    protected override async Task MigrateAsync()
    {
        // Lock before reading. On SQLite a transaction that has read cannot write once another connection has
        // committed (SQLITE_BUSY_SNAPSHOT): it retries until it times out, and the site answers 503 meanwhile.
        // Requests during the first start do commit, so the read and the write below must not leave a gap.
        // There is no lock for user groups; KeyValues is the one that guards migration state.
        using var scope = _scopeProvider.CreateCoreScope();
        scope.EagerWriteLock(UmbConstants.Locks.KeyValues);

        var adminGroup = await _userGroupService.GetAsync(UmbConstants.Security.AdminGroupAlias);

        if (adminGroup is not null && !adminGroup.AllowedSections.Contains(SectionAlias))
        {
            adminGroup.AddAllowedSection(SectionAlias);
            await _userGroupService.UpdateAsync(adminGroup, UmbConstants.Security.SuperUserKey);
        }

        // Always completed: an inner scope left incomplete rolls the migration's own transaction back.
        scope.Complete();
    }
}
