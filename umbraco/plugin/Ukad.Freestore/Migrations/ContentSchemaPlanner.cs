namespace Ukad.Freestore.Migrations;

/// <summary>One picker data type the schema needs. The key is fixed so every environment gets the same one.</summary>
public sealed record PickerDataTypeSpec(string EditorUiAlias, string Name, Guid Key);

/// <summary>One document type to create: a single picker property in a "Commerce" group.</summary>
public sealed record DocumentTypeSpec(
    string Alias,
    string Name,
    string Icon,
    bool AllowedAsRoot,
    Guid Key,
    Guid GroupKey,
    Guid PropertyKey,
    string PropertyAlias,
    string PropertyName,
    PickerDataTypeSpec Picker,
    IReadOnlyList<string> AllowedChildAliases);

/// <summary>What the site has now, as far as the schema is concerned.</summary>
/// <param name="DocumentTypes">Every document type, key → alias.</param>
public sealed record ExistingSchema(
    IReadOnlyDictionary<Guid, string> DocumentTypes,
    bool StorePropertyExists,
    IReadOnlyDictionary<string, Guid> PickerDataTypeKeys);

/// <summary>The aliases the Freestore Settings → Defaults tab is set to (or their defaults).</summary>
public sealed record SchemaAliases(
    string CategoryPageAlias,
    IReadOnlyList<string> ProductPageAliases,
    string CategoryIdPropertyAlias,
    string ProductIdPropertyAlias,
    string StoreIdPropertyAlias);

public sealed record ContentSchemaPlan(
    IReadOnlyList<PickerDataTypeSpec> DataTypesToCreate,
    IReadOnlyDictionary<string, Guid> DataTypeKeys,
    IReadOnlyList<DocumentTypeSpec> DocumentTypesToCreate)
{
    public bool IsEmpty => DataTypesToCreate.Count == 0 && DocumentTypesToCreate.Count == 0;
}

/// <summary>
/// F19: decides which part of the content schema (README → Content setup) a site still lacks.
/// Only what is missing is created, so a site that built the schema by hand, or under its own
/// aliases, is left as it is:
/// <list type="bullet">
/// <item>a product or category page type counts as present under the alias the settings name;</item>
/// <item>a type this migration created earlier counts as present by its fixed key, whatever it has
/// been renamed to since (creating it again would collide with that key);</item>
/// <item>the store root counts as present when any document type already carries the store property
/// (a site may keep <c>storeId</c> on its home page), or a <c>storeRoot</c> type exists;</item>
/// <item>a picker data type is reused when any data type already uses that picker.</item>
/// </list>
/// Pure, so the rules are unit-tested; <see cref="CreateContentSchemaMigration"/> applies the result.
/// </summary>
public static class ContentSchemaPlanner
{
    public const string StoreRootAlias = "storeRoot";

    public static readonly PickerDataTypeSpec StorePicker =
        new("Freestore.PropertyEditorUi.StorePicker", "Store Picker", new Guid("3f6b126e-4ccd-4376-8ed2-42754b28a40f"));
    public static readonly PickerDataTypeSpec CategoryPicker =
        new("Freestore.PropertyEditorUi.CategoryPicker", "Category Picker", new Guid("f0fb5fde-03a5-4d64-857b-ce865f007d41"));
    public static readonly PickerDataTypeSpec ProductPicker =
        new("Freestore.PropertyEditorUi.ProductPicker", "Product Picker", new Guid("aebda122-888d-4c01-983a-bd25f8b32334"));

    private static readonly Guid StoreRootKey = new("2ba1ad71-ce79-4334-aaa7-a0a0073ad11e");
    private static readonly Guid CategoryPageKey = new("22645aca-44a7-4063-9d49-d788e80b3ed3");
    private static readonly Guid ProductPageKey = new("1ee6a7b5-e245-478c-aaa5-f34639011d34");
    private static readonly Guid StoreIdPropertyKey = new("14c212f1-c73f-46eb-8788-d738ac1fc4c8");
    private static readonly Guid CategoryIdPropertyKey = new("7583525b-5464-4411-b2c3-55ca061ce173");
    private static readonly Guid ProductIdPropertyKey = new("6150163c-5c78-492f-8745-3c72ee91dfe3");
    private static readonly Guid StoreRootGroupKey = new("492a23ce-bd64-4e36-a8d0-ce551cae38ca");
    private static readonly Guid CategoryPageGroupKey = new("3fdb4c6e-c214-4415-8761-80dbae95dc03");
    private static readonly Guid ProductPageGroupKey = new("fe81db6d-174e-442a-9d25-35e1e53f63bf");

    public static ContentSchemaPlan Plan(SchemaAliases aliases, ExistingSchema existing)
    {
        var docTypes = new HashSet<string>(existing.DocumentTypes.Values, StringComparer.OrdinalIgnoreCase);

        var productAliases = aliases.ProductPageAliases.Count > 0 ? aliases.ProductPageAliases : ["productPage"];
        var existingProductAliases = productAliases.Where(docTypes.Contains).ToList();
        if (existingProductAliases.Count == 0 && existing.DocumentTypes.TryGetValue(ProductPageKey, out var renamedProduct))
            existingProductAliases.Add(renamedProduct);

        var createProduct = existingProductAliases.Count == 0;
        var createCategory = !docTypes.Contains(aliases.CategoryPageAlias) && !existing.DocumentTypes.ContainsKey(CategoryPageKey);
        var createStore = !existing.StorePropertyExists && !docTypes.Contains(StoreRootAlias) && !existing.DocumentTypes.ContainsKey(StoreRootKey);

        var toCreate = new List<DocumentTypeSpec>();

        // Order matters: a type's allowed children must exist before it is saved.
        if (createProduct)
        {
            toCreate.Add(new DocumentTypeSpec(
                productAliases[0], "Product Page", "icon-box", AllowedAsRoot: false,
                ProductPageKey, ProductPageGroupKey, ProductIdPropertyKey,
                aliases.ProductIdPropertyAlias, "Product", ProductPicker, AllowedChildAliases: []));
        }

        if (createCategory)
        {
            // Category pages nest (Electronics → Watches) and hold the product pages.
            var productChildren = createProduct ? [productAliases[0]] : existingProductAliases;
            toCreate.Add(new DocumentTypeSpec(
                aliases.CategoryPageAlias, "Category Page", "icon-folder", AllowedAsRoot: false,
                CategoryPageKey, CategoryPageGroupKey, CategoryIdPropertyKey,
                aliases.CategoryIdPropertyAlias, "Category", CategoryPicker,
                AllowedChildAliases: [aliases.CategoryPageAlias, .. productChildren]));
        }

        if (createStore)
        {
            toCreate.Add(new DocumentTypeSpec(
                StoreRootAlias, "Store Root", "icon-store", AllowedAsRoot: true,
                StoreRootKey, StoreRootGroupKey, StoreIdPropertyKey,
                aliases.StoreIdPropertyAlias, "Store", StorePicker,
                AllowedChildAliases: [aliases.CategoryPageAlias]));
        }

        var dataTypeKeys = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var dataTypesToCreate = new List<PickerDataTypeSpec>();
        foreach (var picker in toCreate.Select(d => d.Picker).Distinct())
        {
            if (existing.PickerDataTypeKeys.TryGetValue(picker.EditorUiAlias, out var existingKey))
            {
                dataTypeKeys[picker.EditorUiAlias] = existingKey;
            }
            else
            {
                dataTypesToCreate.Add(picker);
                dataTypeKeys[picker.EditorUiAlias] = picker.Key;
            }
        }

        return new ContentSchemaPlan(dataTypesToCreate, dataTypeKeys, toCreate);
    }
}
