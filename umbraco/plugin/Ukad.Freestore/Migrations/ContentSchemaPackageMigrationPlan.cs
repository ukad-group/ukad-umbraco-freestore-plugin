using Umbraco.Cms.Core.Packaging;

namespace Ukad.Freestore.Migrations;

/// <summary>
/// F19: the package's schema migration. A package migration (not the start-up plan in
/// <see cref="CommerceMigrationHandler"/>) so it follows the site's
/// <c>Umbraco:CMS:Unattended:PackageMigrationsUnattended</c> setting: by default it runs on start-up,
/// and with that setting off it waits in the backoffice Packages section until someone runs it.
/// Umbraco finds the plan by type; nothing registers it.
/// </summary>
public class ContentSchemaPackageMigrationPlan : PackageMigrationPlan
{
    /// <summary>Must match <c>name</c> in wwwroot/umbraco-package.json, so the Packages section shows both as one package.</summary>
    public const string ManifestName = "Freestore for Umbraco";

    /// <summary>Its own plan name, so its state is kept apart from the start-up plan ("Freestore").</summary>
    public const string PlanName = "Freestore.ContentSchema";

    public ContentSchemaPackageMigrationPlan()
        : base(ManifestName, PlanName)
    {
    }

    protected override void DefinePlan()
    {
        To<CreateContentSchemaMigration>(new Guid("75fc3ec2-fc49-4921-bf8e-4b6bafed16ba"));
    }
}
