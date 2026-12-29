using System.Text.Json;
using Ukad.Freestore.Migrations;

namespace Ukad.Freestore.Tests;

/// <summary>
/// F19: which part of the content schema the package migration creates. The rule is "only what is
/// missing", so a site that built the schema by hand, or under its own aliases, is left alone.
/// </summary>
public class ContentSchemaPlannerTests
{
    private static readonly SchemaAliases Defaults =
        new("categoryPage", ["productPage"], "categoryId", "productId", "storeId");

    private static ExistingSchema Site(IEnumerable<string>? docTypes = null, bool storeProperty = false,
        Dictionary<string, Guid>? pickers = null)
        => new((docTypes ?? []).ToDictionary(_ => Guid.NewGuid(), alias => alias), storeProperty,
               pickers ?? new Dictionary<string, Guid>());

    [Fact]
    public void New_site_gets_the_three_document_types_and_three_pickers()
    {
        var plan = ContentSchemaPlanner.Plan(Defaults, Site());

        Assert.Equal(["productPage", "categoryPage", "storeRoot"], plan.DocumentTypesToCreate.Select(d => d.Alias));
        Assert.Equal(
            ["Freestore.PropertyEditorUi.ProductPicker", "Freestore.PropertyEditorUi.CategoryPicker", "Freestore.PropertyEditorUi.StorePicker"],
            plan.DataTypesToCreate.Select(d => d.EditorUiAlias));

        var product = plan.DocumentTypesToCreate.Single(d => d.Alias == "productPage");
        var category = plan.DocumentTypesToCreate.Single(d => d.Alias == "categoryPage");
        var store = plan.DocumentTypesToCreate.Single(d => d.Alias == "storeRoot");

        Assert.Equal(("productId", ContentSchemaPlanner.ProductPicker), (product.PropertyAlias, product.Picker));
        Assert.Equal(("categoryId", ContentSchemaPlanner.CategoryPicker), (category.PropertyAlias, category.Picker));
        Assert.Equal(("storeId", ContentSchemaPlanner.StorePicker), (store.PropertyAlias, store.Picker));

        // README tree: store root at the root, category pages nest and hold product pages.
        Assert.True(store.AllowedAsRoot);
        Assert.False(category.AllowedAsRoot);
        Assert.False(product.AllowedAsRoot);
        Assert.Equal(["categoryPage"], store.AllowedChildAliases);
        Assert.Equal(["categoryPage", "productPage"], category.AllowedChildAliases);
        Assert.Empty(product.AllowedChildAliases);
    }

    [Fact]
    public void Site_that_built_the_schema_by_hand_gets_nothing()
    {
        var plan = ContentSchemaPlanner.Plan(Defaults,
            Site(["storeRoot", "categoryPage", "productPage"], storeProperty: true,
                 pickers: new() { ["Freestore.PropertyEditorUi.StorePicker"] = Guid.NewGuid() }));

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Aliases_are_compared_like_Umbraco_does_case_insensitively()
    {
        var plan = ContentSchemaPlanner.Plan(Defaults, Site(["StoreRoot", "CategoryPage", "ProductPage"]));

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Custom_aliases_from_the_settings_count_as_the_schema()
    {
        var custom = new SchemaAliases("shopCategory", ["shopProduct", "bundle"], "catalogCategory", "catalogProduct", "shop");

        var plan = ContentSchemaPlanner.Plan(custom, Site(["shopCategory", "bundle"], storeProperty: true));

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Missing_types_are_created_under_the_configured_aliases()
    {
        var custom = new SchemaAliases("shopCategory", ["shopProduct", "bundle"], "catalogCategory", "catalogProduct", "shop");

        var plan = ContentSchemaPlanner.Plan(custom, Site());

        var product = plan.DocumentTypesToCreate.Single(d => d.Picker == ContentSchemaPlanner.ProductPicker);
        var category = plan.DocumentTypesToCreate.Single(d => d.Picker == ContentSchemaPlanner.CategoryPicker);
        var store = plan.DocumentTypesToCreate.Single(d => d.Picker == ContentSchemaPlanner.StorePicker);
        Assert.Equal(("shopProduct", "catalogProduct"), (product.Alias, product.PropertyAlias));
        Assert.Equal(("shopCategory", "catalogCategory"), (category.Alias, category.PropertyAlias));
        Assert.Equal(("storeRoot", "shop"), (store.Alias, store.PropertyAlias));
        Assert.Equal(["shopCategory", "shopProduct"], category.AllowedChildAliases);
    }

    [Fact]
    public void A_new_category_page_lists_the_product_pages_the_site_already_has()
    {
        var aliases = Defaults with { ProductPageAliases = ["productPage", "bundlePage"] };

        var plan = ContentSchemaPlanner.Plan(aliases, Site(["productPage", "bundlePage"]));

        Assert.DoesNotContain(plan.DocumentTypesToCreate, d => d.Picker == ContentSchemaPlanner.ProductPicker);
        var category = plan.DocumentTypesToCreate.Single(d => d.Alias == "categoryPage");
        Assert.Equal(["categoryPage", "productPage", "bundlePage"], category.AllowedChildAliases);
    }

    [Fact]
    public void Types_created_earlier_and_renamed_since_are_found_by_their_key()
    {
        // e.g. productPage renamed to shopProduct in the backoffice, then the migration runs again
        // (a new environment, a Deploy/uSync import): creating productPage would reuse a taken key.
        var keys = ContentSchemaPlanner.Plan(Defaults, Site()).DocumentTypesToCreate.ToDictionary(d => d.Alias, d => d.Key);
        var renamed = new Dictionary<Guid, string>
        {
            [keys["productPage"]] = "shopProduct",
            [keys["categoryPage"]] = "shopCategory",
            [keys["storeRoot"]] = "shop",
        };

        var plan = ContentSchemaPlanner.Plan(Defaults, new ExistingSchema(renamed, false, new Dictionary<string, Guid>()));

        Assert.Empty(plan.DocumentTypesToCreate);
    }

    [Fact]
    public void A_new_category_page_lists_a_renamed_product_page()
    {
        var keys = ContentSchemaPlanner.Plan(Defaults, Site()).DocumentTypesToCreate.ToDictionary(d => d.Alias, d => d.Key);
        var site = new ExistingSchema(new Dictionary<Guid, string> { [keys["productPage"]] = "shopProduct" }, true,
            new Dictionary<string, Guid>());

        var plan = ContentSchemaPlanner.Plan(Defaults, site);

        var category = Assert.Single(plan.DocumentTypesToCreate);
        Assert.Equal(["categoryPage", "shopProduct"], category.AllowedChildAliases);
    }

    [Fact]
    public void Store_property_on_any_type_means_no_store_root()
    {
        // e.g. storeId kept on the site's home page, which then holds the category pages
        var plan = ContentSchemaPlanner.Plan(Defaults, Site(["home"], storeProperty: true));

        Assert.DoesNotContain(plan.DocumentTypesToCreate, d => d.Alias == "storeRoot");
        Assert.DoesNotContain(plan.DataTypesToCreate, d => d == ContentSchemaPlanner.StorePicker);
    }

    [Fact]
    public void Existing_picker_data_types_are_reused_not_duplicated()
    {
        var existingCategoryPicker = Guid.NewGuid();

        var plan = ContentSchemaPlanner.Plan(Defaults,
            Site(pickers: new() { [ContentSchemaPlanner.CategoryPicker.EditorUiAlias] = existingCategoryPicker }));

        Assert.DoesNotContain(plan.DataTypesToCreate, d => d == ContentSchemaPlanner.CategoryPicker);
        Assert.Equal(existingCategoryPicker, plan.DataTypeKeys[ContentSchemaPlanner.CategoryPicker.EditorUiAlias]);
        Assert.Equal(ContentSchemaPlanner.ProductPicker.Key, plan.DataTypeKeys[ContentSchemaPlanner.ProductPicker.EditorUiAlias]);
    }

    [Fact]
    public void Keys_are_fixed_so_every_environment_creates_the_same_items()
    {
        var first = ContentSchemaPlanner.Plan(Defaults, Site());
        var second = ContentSchemaPlanner.Plan(Defaults, Site());

        Assert.Equal(first.DocumentTypesToCreate.Select(d => (d.Key, d.GroupKey, d.PropertyKey)),
                     second.DocumentTypesToCreate.Select(d => (d.Key, d.GroupKey, d.PropertyKey)));

        var allKeys = first.DocumentTypesToCreate.SelectMany(d => new[] { d.Key, d.GroupKey, d.PropertyKey })
            .Concat(first.DataTypesToCreate.Select(d => d.Key)).ToList();
        Assert.Equal(allKeys.Count, allKeys.Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, allKeys);
    }

    [Fact]
    public void Plan_name_matches_the_backoffice_manifest()
    {
        // The Packages section joins a migration plan to its package by name.
        var manifest = Path.Combine(PluginDirectory(), "wwwroot", "umbraco-package.json");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));

        Assert.Equal(ContentSchemaPackageMigrationPlan.ManifestName, json.RootElement.GetProperty("name").GetString());
    }

    private static string PluginDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Ukad.Freestore");
            if (File.Exists(Path.Combine(candidate, "Ukad.Freestore.csproj")))
                return candidate;
        }
        throw new DirectoryNotFoundException("Could not find the plugin project above " + AppContext.BaseDirectory);
    }
}
