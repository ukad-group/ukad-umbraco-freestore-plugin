using Ukad.Freestore.Models;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Infrastructure.Migrations;
using UmbConstants = Umbraco.Cms.Core.Constants;

namespace Ukad.Freestore.Migrations;

/// <summary>
/// F19: creates the document types and picker data types from the README's "Content setup" on
/// install, so a new site has a schema to build its content tree on. Only what is missing is
/// created (<see cref="ContentSchemaPlanner"/>); nothing existing is changed. Templates are not
/// created: rendering belongs to the site.
///
/// This is convenience, not something the site needs in order to start, so a failure is logged
/// with the manual fallback and the migration completes instead of stopping the boot.
/// </summary>
public class CreateContentSchemaMigration : AsyncMigrationBase
{
    private const string GroupAlias = "commerce";
    private const string GroupName = "Commerce";
    private const string SettingsKeyPrefix = "Freestore.";

    private readonly IContentTypeService _contentTypeService;
    private readonly IDataTypeService _dataTypeService;
    private readonly PropertyEditorCollection _propertyEditors;
    private readonly IConfigurationEditorJsonSerializer _configurationEditorJsonSerializer;
    private readonly IShortStringHelper _shortStringHelper;
    private readonly IKeyValueService _keyValueService;

    public CreateContentSchemaMigration(
        IMigrationContext context,
        IContentTypeService contentTypeService,
        IDataTypeService dataTypeService,
        PropertyEditorCollection propertyEditors,
        IConfigurationEditorJsonSerializer configurationEditorJsonSerializer,
        IShortStringHelper shortStringHelper,
        IKeyValueService keyValueService)
        : base(context)
    {
        _contentTypeService = contentTypeService;
        _dataTypeService = dataTypeService;
        _propertyEditors = propertyEditors;
        _configurationEditorJsonSerializer = configurationEditorJsonSerializer;
        _shortStringHelper = shortStringHelper;
        _keyValueService = keyValueService;
    }

    protected override async Task MigrateAsync()
    {
        try
        {
            await CreateMissingSchemaAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex,
                "Freestore: could not create the content schema (document types storeRoot, categoryPage, productPage and their picker data types). " +
                "Create them in the backoffice as described in the package README, section 'Content setup'.");
        }
    }

    private async Task CreateMissingSchemaAsync()
    {
        var aliases = ReadAliases();
        var existing = await ReadExistingSchemaAsync(aliases);
        var plan = ContentSchemaPlanner.Plan(aliases, existing);

        if (plan.IsEmpty)
        {
            Logger.LogInformation("Freestore: the content schema is already in place, nothing to create");
            return;
        }

        foreach (var picker in plan.DataTypesToCreate)
            await CreateDataTypeAsync(picker);

        foreach (var spec in plan.DocumentTypesToCreate)
            await CreateDocumentTypeAsync(spec, plan.DataTypeKeys[spec.Picker.EditorUiAlias]);

        Logger.LogInformation(
            "Freestore: created data types [{DataTypes}] and document types [{DocumentTypes}]",
            string.Join(", ", plan.DataTypesToCreate.Select(d => d.Name)),
            string.Join(", ", plan.DocumentTypesToCreate.Select(d => d.Alias)));
    }

    /// <summary>The aliases from Freestore Settings → Defaults, falling back to the same defaults the settings use.</summary>
    private SchemaAliases ReadAliases()
    {
        var defaults = new CommerceSettings();
        string Read(string key, string fallback)
        {
            var value = _keyValueService.GetValue(SettingsKeyPrefix + key);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        var productPageAliases = Read(nameof(CommerceSettings.ProductPageAliases), defaults.ProductPageAliases)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return new SchemaAliases(
            Read(nameof(CommerceSettings.CategoryPageAlias), defaults.CategoryPageAlias),
            productPageAliases,
            Read(nameof(CommerceSettings.CategoryIdPropertyAlias), defaults.CategoryIdPropertyAlias),
            Read(nameof(CommerceSettings.ProductIdPropertyAlias), defaults.ProductIdPropertyAlias),
            Read(nameof(CommerceSettings.StoreIdPropertyAlias), defaults.StoreIdPropertyAlias));
    }

    private async Task<ExistingSchema> ReadExistingSchemaAsync(SchemaAliases aliases)
    {
        var contentTypes = _contentTypeService.GetAll().ToList();
        var storePropertyExists = contentTypes.Any(ct => ct.CompositionPropertyTypes
            .Any(p => string.Equals(p.Alias, aliases.StoreIdPropertyAlias, StringComparison.OrdinalIgnoreCase)));

        var pickerKeys = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var picker in new[] { ContentSchemaPlanner.StorePicker, ContentSchemaPlanner.CategoryPicker, ContentSchemaPlanner.ProductPicker })
        {
            var found = (await _dataTypeService.GetByEditorUiAlias(picker.EditorUiAlias)).FirstOrDefault();
            if (found is not null)
                pickerKeys[picker.EditorUiAlias] = found.Key;
        }

        return new ExistingSchema(contentTypes.ToDictionary(ct => ct.Key, ct => ct.Alias), storePropertyExists, pickerKeys);
    }

    private async Task CreateDataTypeAsync(PickerDataTypeSpec picker)
    {
        // The pickers store a plain ID string ("market-1", "cat-1", "prod-1"), which is what the
        // routing and the API client read back.
        if (!_propertyEditors.TryGet(UmbConstants.PropertyEditors.Aliases.PlainString, out var editor))
            throw new InvalidOperationException($"Property editor '{UmbConstants.PropertyEditors.Aliases.PlainString}' is not available");

        var dataType = new DataType(editor, _configurationEditorJsonSerializer)
        {
            Key = picker.Key,
            Name = picker.Name,
            EditorUiAlias = picker.EditorUiAlias,
            DatabaseType = ValueStorageType.Nvarchar,
        };

        var result = await _dataTypeService.CreateAsync(dataType, UmbConstants.Security.SuperUserKey);
        if (!result.Success)
            throw new InvalidOperationException($"Creating data type '{picker.Name}' failed: {result.Status}");
    }

    private async Task CreateDocumentTypeAsync(DocumentTypeSpec spec, Guid dataTypeKey)
    {
        var dataType = await _dataTypeService.GetAsync(dataTypeKey)
                       ?? throw new InvalidOperationException($"Data type {dataTypeKey} for '{spec.Alias}' not found");

        var contentType = new ContentType(_shortStringHelper, UmbConstants.System.Root)
        {
            Key = spec.Key,
            Alias = spec.Alias,
            Name = spec.Name,
            Icon = spec.Icon,
            AllowedAsRoot = spec.AllowedAsRoot,
        };

        contentType.AddPropertyGroup(GroupAlias, GroupName);
        var group = contentType.PropertyGroups[GroupAlias];
        group.Key = spec.GroupKey;

        var property = new PropertyType(_shortStringHelper, dataType, spec.PropertyAlias)
        {
            Key = spec.PropertyKey,
            Name = spec.PropertyName,
        };
        contentType.AddPropertyType(property, GroupAlias, GroupName);

        // Children other than itself exist already (the planner orders product → category → store).
        contentType.AllowedContentTypes = AllowedChildren(spec, includeSelf: false, contentType);

        var created = await _contentTypeService.CreateAsync(contentType, UmbConstants.Security.SuperUserKey);
        if (!created.Success)
            throw new InvalidOperationException($"Creating document type '{spec.Alias}' failed: {created.Result}");

        // A type can only list itself once it has been saved (category pages nest).
        if (spec.AllowedChildAliases.Contains(spec.Alias, StringComparer.OrdinalIgnoreCase))
        {
            var saved = _contentTypeService.Get(spec.Key)
                        ?? throw new InvalidOperationException($"Document type '{spec.Alias}' not found after it was created");
            saved.AllowedContentTypes = AllowedChildren(spec, includeSelf: true, saved);
            var updated = await _contentTypeService.UpdateAsync(saved, UmbConstants.Security.SuperUserKey);
            if (!updated.Success)
                throw new InvalidOperationException($"Allowing '{spec.Alias}' under itself failed: {updated.Result}");
        }
    }

    private List<ContentTypeSort> AllowedChildren(DocumentTypeSpec spec, bool includeSelf, IContentType self)
    {
        var children = new List<ContentTypeSort>();
        foreach (var alias in spec.AllowedChildAliases)
        {
            var isSelf = string.Equals(alias, spec.Alias, StringComparison.OrdinalIgnoreCase);
            if (isSelf && !includeSelf)
                continue;

            var child = isSelf ? self : _contentTypeService.Get(alias);
            if (child is not null)
                children.Add(new ContentTypeSort(child.Key, children.Count, child.Alias));
        }
        return children;
    }
}
