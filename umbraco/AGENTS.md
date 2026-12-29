# Umbraco eCommerce Plugin - Architecture & Implementation Guide

## Overview

This document outlines the architecture and implementation plan for an Umbraco plugin that integrates with the headless Freestore. The plugin enables Umbraco sites to leverage the Freestore API while maintaining full content management control in Umbraco.

**Target Umbraco Version**: 17.x (LTS - Long Term Support with .NET 10). The sample site and the plugin's
floor are both **17.8.2**: the lowest version checked with no known advisories in Umbraco or in the packages it
brings in (17.0.0 carries five in Umbraco itself, two of them high, plus vulnerable transitive packages, F18). A
site on an older 17.x has to update Umbraco before it can take the plugin. The ceiling is **below 18**: both
Umbraco references are `[17.8.2,18.0.0)`, which is what Marketplace reads as the supported range (F26; any
`Umbraco.Cms.*` dependency counts).

**Dependencies (F18).** The plugin references only what it uses: `Umbraco.Cms.Web.Common` (brings Core and
Infrastructure) and `Umbraco.Cms.Api.Management` (brings Api.Common), not the `Umbraco.Cms` metapackage, which would
push a database provider, the Delivery API, Examine and ImageSharp into every site that installs it. It also declares
`<FrameworkReference Include="Microsoft.AspNetCore.App" />` (so does the test project), which lets NuGet drop the
packages the shared framework provides, exactly as it does in a site. Don't pin transitive packages in the plugin: a
consumer would inherit the minimum. The one exception is a security fix that no Umbraco 17 release brings yet:
`Microsoft.Bcl.Cryptography` 10.0.16 (CVE-2026-128145); its csproj comment says when to drop it. CI's
`dotnet list package --vulnerable` check is what notices the next one.

**Azure is an add-on.** `Ukad.Freestore` does not reference the Azure SDK. The Azure Blob photo provider is its own
package, `plugin/Ukad.Freestore.AzureBlob` (`AzureBlobPhotoProvider` + `AzureBlobPhotoComposer`, which Umbraco finds on
its own): it references the plugin and `Azure.Storage.Blobs`, and has **its own version and release** (tag
`umbraco-azureblob-v<version>`), so a core release needs no new add-on. It is still built against the core in this
repository (project reference), and its package depends on `Ukad.Freestore [that core's version, its next major)`,
written by the csproj's `UseCoreVersionRange` target (NuGet only knows "this version or later" for a project reference).
The lower bound can't be set by hand: the add-on's assembly references the core assembly it was built with, and .NET
loads only that version or a newer one. The core therefore keeps `IPhotoStorageProvider` and its types compatible within
a major. CI checks the packed range.
The core keeps the `IPhotoStorageProvider` seam: `GET photo-provider/settings` returns `providers` (what is registered),
the Photo Provider tab builds its list from that and says when none, or not the saved one, is installed, and the
product editor hides the photo browser in both cases. Another provider is another add-on package of the same shape.
The sample site references the add-on. Guarded by `PhotoProviderPackageTests` (the core assembly references no
`Azure.*`), CI's package check (no `Azure.*` dependency in the core `.nuspec`) and the smoke test (no
`Azure.Storage.*.dll` in a site with the core alone). Both packages carry `icon.png` (`plugin/Ukad.Freestore/icon.png`,
256 px, from the sample site's `ukad-u.png`): Marketplace shows the icon of the published package, and a version
already published can't be given another.

**Status**: Phase 1-4 Complete - Core Implementation + Products Workspace View, Upgraded to Umbraco 17, Configurable Defaults, Product Variant Support, real Cart & Checkout with Nets Easy payments, and a "Commerce" backoffice section (Orders/Carts/Discounts/Currencies/Countries/Order Statuses/Property Templates/Tax Classes/Analytics)

**Last Updated**: 2026-08-17

---

## Context Modules

Claude Code supports `/ctx-*` commands; Codex should open the matching `.claude/commands/*.md` file.

- **`/ctx-umbraco`** - Umbraco CMS plugin context (`.claude/commands/ctx-umbraco.md`)

## Backoffice UI

**Read [docs/DESIGN-SYSTEM.md](docs/DESIGN-SYSTEM.md) before adding or changing any backoffice UI.**
Every Commerce surface shares one design kit —
`plugin/Ukad.Freestore/wwwroot/components/shared/commerce-ui.js` (`commerceStyles` plus
`viewHeader`/`viewFooter`/`errorBanner`/`toastError`/`toastSuccess`/`loadingState`/`emptyState`/
`pager`/`searchBar`/`formRow`/`iconButton`/`pill`/`modalShell`/`modalActions`/`confirmDelete`). Use
those instead of writing a local variant: one modal pattern, one table, one row-action, one confirm.
A failed save/delete/create is a **toast** (`toastError(this, headline, responseBody)`, which unwraps
ProblemDetails); `errorBanner` is for state the view is stuck in.

## Specialist Agents

Claude Code supports subagents; Codex should open the matching `.claude/agents/*.md` file.

- **`umbraco-17-expert`** - Umbraco 17 expert guidance (`.claude/agents/umbraco-17-expert.md`)

## Store selection (storeRoot)

The **root content node carries the store**: a `storeRoot` node with a `storeId` (Store Picker), and
every descendant resolves its market by walking up to it — the same ancestor lookup
`CategoryPickerApiController.GetValueWithAncestorFallback` uses, so backoffice and storefront agree.
That is what decides which store a product is read from and which store an order is saved to. One
site can serve several markets by giving each branch its own store node; the global
`Freestore.MarketId` setting is a legacy fallback, not the model.

`/cart` and `/checkout` are reserved paths outside the content tree, so they have no ancestor to
walk — the sample site remembers the resolved store in an `freestore_store` cookie
(`sample-site/.../Services/StoreContext.cs`) and sends it as `X-Market-ID`.

**Full guide, including the payment wiring: [docs/SAMPLE-CONTENT.md](docs/SAMPLE-CONTENT.md).**

---

## Project Structure

```
/umbraco/
├── CLAUDE.md                           # This file - Architecture and planning
├── Ukad.Freestore.sln                   # Solution file
├── plugin/
│   └── Ukad.Freestore/         # Plugin package project
│       ├── Ukad.Freestore.csproj
│       ├── Models/                     # DTOs for API communication
│       ├── Services/                   # API client and settings service
│       ├── Controllers/                # Backoffice API controllers
│       ├── ContentFinders/             # Product URL routing
│       ├── Composers/                  # DI registration
│       ├── Security/                   # CommerceAccess tiers + section handler
│       └── wwwroot/App_Plugins/        # Lit components for backoffice
│           └── Freestore/
│               ├── umbraco-package.json
│               ├── components/settings/    # Settings dashboard
│               ├── components/propertyEditors/  # Category picker
│               ├── components/workspaceViews/   # Products workspace view
│               └── lang/                   # Localization
└── sample-site/
    └── Ukad.Freestore.Demo/            # Sample Umbraco 14 site
        └── Ukad.Freestore.Demo.csproj
```

---

## Core Concept: Single-Node Routing

### The Approach

The plugin uses **single-node routing** where category pages handle both category listings AND product detail pages:

```
Umbraco Content Tree              Freestore API
═══════════════════════════════   ══════════════════════
Home
└── Shop
    ├── Electronics [Category]  →  Maps to "electronics-123"
    │                            →  Handles category listing + product details
    ├── Clothing [Category]     →  Maps to "clothing-456"
    │                            →  Handles category listing + product details
    └── Books [Category]        →  Maps to "books-789"
                                 →  Handles category listing + product details
```

### How It Works

1. **Category Nodes**: Each Umbraco category node maps to a specific eCommerce category
2. **No Product Template Nodes**: Product pages are rendered dynamically through category pages
3. **Smart Routing**: `ProductContentFinder` detects product URLs and routes to category pages with product context
4. **Dual-Mode Controller**: `CategoryPageController` detects if request is for product or category listing

### URL Structure

```
/shop/electronics              → Category listing page (CategoryPageController)
/shop/electronics/laptop-xyz   → Product detail page (routes to Electronics category with product context)
/shop/electronics/mouse-abc    → Product detail page (routes to Electronics category with product context)
/prod-123                      → Product-only URL (fallback, finds appropriate category page)
```

---

## Architecture Decisions

### Technology Stack

| Component | Technology | Version |
|-----------|-----------|---------|
| **Umbraco CMS** | Umbraco CMS | 17.8.2 sample site and plugin floor (LTS) |
| **Backoffice UI** | Lit (Web Components) | Latest |
| **Backend** | .NET | 10 |
| **API Client** | HttpClient | Built-in |
| **Package Distribution** | NuGet | - |

### Why Umbraco 17?

- **Long Term Support (LTS)** release with extended support until November 2027
- Modern, future-proof architecture (Bellissima backoffice)
- Web Components (Lit) replace legacy AngularJS
- Better TypeScript support
- Improved performance and developer experience
- .NET 10 support with latest framework features
- Active development and commercial backing

---

## Plugin Architecture

### High-Level Components

```
┌──────────────────────────────────────────────────────────────────────┐
│                       Umbraco Backoffice                             │
│  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐  ┌─────────┐ │
│  │   Settings   │  │   Category   │  │   Products   │  │Dashboard│ │
│  │  Panel (Lit) │  │ Picker (Lit) │  │Workspace View│  │  (Lit)  │ │
│  └──────────────┘  └──────────────┘  └──────────────┘  └─────────┘ │
└──────────────────────────────────────────────────────────────────────┘
                            │
                            ▼
┌─────────────────────────────────────────────────────────┐
│              Plugin Backend (.NET Controllers)          │
│  ┌────────────────┐  ┌──────────────┐  ┌─────────────┐ │
│  │   Settings     │  │  Category    │  │   Product   │ │
│  │   Service      │  │  API Proxy   │  │   Routing   │ │
│  └────────────────┘  └──────────────┘  └─────────────┘ │
└─────────────────────────────────────────────────────────┘
                            │
                            ▼ HTTP/REST
┌─────────────────────────────────────────────────────────┐
│              Freestore API (Freestore.Api)                  │
│   /api/v1/tenants/{tenantId}/markets/{marketId}/...    │
└─────────────────────────────────────────────────────────┘
```

### Plugin Structure

```
YourBrand.Umbraco.Commerce/
├── App_Plugins/
│   └── YourBrandCommerce/
│       ├── manifest.ts                    # Package manifest (Umbraco 14)
│       ├── components/
│       │   ├── settings/
│       │   │   ├── settings-dashboard.element.ts
│       │   │   └── settings-dashboard.element.css
│       │   ├── propertyEditors/
│       │   │   ├── category-picker.element.ts
│       │   │   ├── category-picker-config.element.ts
│       │   │   └── category-picker.element.css
│       │   └── dashboards/
│       │       ├── commerce-dashboard.element.ts
│       │       └── commerce-dashboard.element.css
│       └── lang/
│           └── en-us.json
├── Controllers/
│   ├── CommerceSettingsApiController.cs   # Settings CRUD (Management API)
│   ├── CategoryPickerApiController.cs     # Fetch categories (Management API)
│   └── ProductRouteController.cs          # Handle product URLs
├── Services/
│   ├── ICommerceSettingsService.cs
│   ├── CommerceSettingsService.cs         # Settings management
│   ├── OutboundRequestGuard.cs            # What the Test Connection buttons may call (F14)
│   ├── ICommerceApiClient.cs
│   └── CommerceApiClient.cs               # HTTP client to Freestore API
├── ContentFinders/
│   └── ProductContentFinder.cs            # Product URL routing
├── Models/
│   ├── CommerceSettings.cs                # Settings model
│   ├── Category.cs                        # Category DTO
│   └── Product.cs                         # Product DTO
├── DocumentTypes/
│   ├── CategoryPageDocumentType.cs        # Category node definition
│   └── ProductPageDocumentType.cs         # Product template definition
├── Composers/
│   └── CommerceComposer.cs                # DI registration
└── YourBrand.Umbraco.Commerce.csproj
```

---

## Key Features

### 1. Dynamic Configuration Panel

**Problem Solved**: No redeployment needed for config changes.

**Implementation**: Settings dashboard in Umbraco backoffice (Settings section).

**Stored Settings**:
```json
{
  "apiBaseUrl": "https://api.yourplatform.com/api/v1",
  "tenantId": "tenant-a",
  "apiKey": "your-api-key",
  "productPageAlias": "productPage",
  "storeIdPropertyAlias": "storeId",
  "productIdPropertyAlias": "productId"
}
```

**Note**: `marketId` is no longer part of the global settings — a single Umbraco site can now serve multiple markets, so market/store is chosen per-node via the new Store Picker property editor (`storeId` property) instead.

**Storage Location**: Umbraco database (key-value table or custom table)

**Features**:
- Live editing in backoffice
- "Test Connection" button to validate settings
- API key goes from the field straight into the database and is never sent back to the browser: the
  dashboard gets only `apiKeySet`, and leaving the field empty on save keeps the stored key
- No web.config changes required

### 2. Category Picker Property Editor

**Purpose**: Allow editors to select an eCommerce category for each Umbraco category node.

**UI**: Dropdown populated from Freestore API (fetches categories from configured tenant/market)

**Example Usage**:
```
Category Node: "Electronics"
├── Property: Category (Category Picker)
│   └── Selected: "electronics-123" (from API)
├── Property: Description (Rich Text)
└── Property: Banner Image (Media Picker)
```

### 3. Product URL Routing

**Custom Content Finder** intercepts product URLs and routes them to category pages with product context.

**Flow**:
1. User visits `/shop/electronics/laptop-xyz`
2. `ProductContentFinder` steps aside if Umbraco has a published page at the full path, of any type (it runs before
   Umbraco's own finder, so a Product Page node named after its product would otherwise be shadowed and get no URL)
3. Finds category node at `/shop/electronics`
4. Reads `CategoryId` property from category node
5. Fetches product from Freestore API by ID, then by slug (`GET /products/by-slug/{slug}`, store-scoped; 2min cache). Only an **active** product has a page (F07): `GetProductAsync` returns active ones unless `includeAllStatuses` is set (the backoffice workspace does), and the finder checks `Product.IsActive` itself
6. Routes to category node and stores product data in `HttpContext.Items`
7. `CategoryPageController` detects product context and renders `ProductPage.cshtml`

**Single-Segment URLs** (fallback):
1. User visits `/prod-123` (no category in URL) and no page has that URL
2. `ProductContentFinder` fetches product from API
3. Finds matching category page (by product's categoryId)
4. Falls back to ANY category page if no match
5. Routes with product context

**Implementation** (Pseudocode):
```csharp
public class ProductContentFinder : IContentFinder
{
    public bool TryFindContent(IPublishedRequestBuilder request)
    {
        var path = request.Uri.GetAbsolutePathDecoded();
        // Parse: /shop/electronics/laptop-xyz

        // 1. Find category node (/shop/electronics)
        var categoryNode = FindCategoryNode(path);

        // 2. Check if has Product template child
        var productTemplate = categoryNode.Children
            .FirstOrDefault(x => x.ContentType.Alias == "productPage");

        // 3. Extract product slug (laptop-xyz)
        var productSlug = GetProductSlug(path);

        // 4. Fetch product from API
        var categoryId = categoryNode.Value<string>("categoryId");
        var product = _apiClient.GetProductBySlug(categoryId, productSlug);

        // 5. Route to product template
        request.SetPublishedContent(productTemplate);
        request.SetRouteValues(new { product });

        return true;
    }
}
```

### 4. Document Types (Content Types)

#### **Category Page**
```
Alias: categoryPage (configurable in Settings → Freestore Settings → Defaults)
Allowed Templates: CategoryPage
Properties:
- categoryId (Category Picker) - Maps to eCommerce category
  (Property alias configurable in Settings → Defaults)
- description (Rich Text Editor) - Category description/SEO
- bannerImage (Media Picker) - Category banner
- productsPerPage (Numeric) - Pagination settings
- productLayout (Dropdown) - Grid/List view option

Allowed Child Types: categoryPage, productPage
```

**Note**: The `categoryPage` document type alias and `categoryId` property alias are now configurable defaults. Change them in Settings → Freestore Settings → Defaults tab if integrating with existing Umbraco sites.

**Created on install (F19).** `Migrations/ContentSchemaPackageMigrationPlan.cs` is an Umbraco *package* migration (plan
`Freestore.ContentSchema`, package name `Freestore for Umbraco`, which must equal `name` in `umbraco-package.json`), so it
follows `PackageMigrationsUnattended`: start-up by default, otherwise Packages → Run pending package migrations. Its
step `CreateContentSchemaMigration` creates the three picker data types and `storeRoot` / `categoryPage` / `productPage`
with one picker property each (group "Commerce", not mandatory, no template), under the aliases on the Defaults tab.
What to create is decided by `ContentSchemaPlanner` (pure, covered by `ContentSchemaPlannerTests`): only what is
missing, by alias, by the store property on any type, or by the fixed key of a type it created and someone renamed.
Keys are fixed so Deploy/uSync see the same items everywhere. A failure is logged and rolls back, and the step runs
again at the next start; it never stops the boot. The richer properties listed below (description, banner, ...) are
the site's to add.

#### **Product Page** (Template Node)
```
Alias: productPage (one of possibly several — configurable list in Settings → Freestore Settings → Defaults)
Allowed Templates: ProductPage
Properties:
- seoOverrides (Composition) - Optional SEO overrides
- relatedContent (Content Picker) - Link to blog posts etc.
- productLayout (Dropdown) - Layout variations

Allowed Child Types: None
Allowed At Root: false
```

**Note**: "Product Page Aliases" in Settings → Freestore Settings → Defaults is a list, not a single alias — sites that model products with more than one content type (e.g. simple vs. bundle products) can add each alias so all of them get the "eCommerce" workspace tab. The tab is exclusive to nodes whose content type alias is in this list (gated by the `Freestore.Condition.IsProductPage` backoffice condition) — category pages and any other content type no longer show it.

---

## Products Workspace View - Advanced Features

### Product Images (focal point, crops, alt text)

Product images are rich `ProductImage` objects (`url`, `altText`, `focalPoint`, `crops`,
`mediaKey`), edited via Umbraco's **native media picker** (`<umb-input-rich-media>`: pick / upload /
reorder / native focal-point + crop editor); external provider/URL images live in a secondary list.
A single global crop (width×height) and a focal-point toggle are configured in **Settings →
Freestore Settings → Images**, applied to every image added via the picker. Bare URL strings are still accepted end-to-end (backward compatible — no DB reset).

**Full guide, including how to render focal-point-aware images on a storefront:
[docs/PRODUCT-IMAGES.md](docs/PRODUCT-IMAGES.md).**

### User Authentication & Version Tracking

A product version's author is the **signed-in backoffice user, decided on the server**. The browser sends no author:
whatever a client puts in a body (`versionCreatedBy`) is only a claim, and the history is an audit trail.

**Implementation** (`CategoryPickerApiController.CurrentAuthor()`):
```csharp
var user = _backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
// the first non-blank of user.Email, user.Username, user.Name; "system" if none resolves
```
- `UpdateProduct` records that identity as the new version's author (`X-User-ID` to the API, and it overwrites
  `Product.VersionCreatedBy` in the body); `CreateProduct` sets it on the new product. The body's value is
  ignored, and `CreateProductRequest` no longer has the field.
- `CommerceApiClient` forwards it as `X-User-ID`; version history shows the real user (e.g. "admin@example.com").
- Never add a client-supplied author back: the dashboard deliberately does not read `UMB_CURRENT_USER_CONTEXT`.
- Covered by `Ukad.Freestore.Tests/ChangeAuthorTests.cs`.

**Limit:** the Freestore API itself still records `X-User-ID` (update/restore) and a create body's
`versionCreatedBy` as given, so the author is only as trustworthy as the caller. The plugin's API key is a
trusted server-side credential, so that holds here; the React admin sends its own value (not yet derived from
the login).

### Product Variant Support

The workspace view supports products with variants, allowing inline editing of variant-specific properties.

**Data Models**:
```csharp
// Product.cs
public class Product
{
    // ... standard fields

    // Variant support
    public bool HasVariants { get; set; } = false;
    public List<VariantOption>? VariantOptions { get; set; }
    public List<ProductVariant>? Variants { get; set; }
}

// ProductVariant.cs
public class ProductVariant
{
    public string Id { get; set; }
    public string Sku { get; set; }
    public decimal Price { get; set; }
    public decimal? SalePrice { get; set; }
    public int StockQuantity { get; set; }
    public int LowStockThreshold { get; set; }
    public List<string>? Images { get; set; }
    // Chosen value per axis, keyed by STABLE alias (not display name) so renames never break variants.
    public List<VariantOptionSelection> Options { get; set; }  // { attributeId?, alias, name, valueAlias, valueName }
    public string Status { get; set; } = "active";
    public bool IsDefault { get; set; }
}
// VariantOptionSelection { AttributeId?, Alias, Name, ValueAlias, ValueName }
// Identity = (AttributeId ?? Alias) + ValueAlias; Name/ValueName are display snapshots.
// The workspace view edits variants as a { axisName: valueName } dict and converts to/from this
// list on load/save (resolving fresh names from the market attribute library).

// VariantOption.cs
public class VariantOption
{
    public string Name { get; set; }      // e.g., "Size"
    public string? Alias { get; set; }
    public string? AttributeId { get; set; }  // set => global (links a market ProductAttribute); null => local
    public List<ProductAttributeValue> Values { get; set; }  // { Name, Alias }
}
```

**Global vs local axes**: the products workspace view labels variant axes **"Attributes"**
(product custom fields are **"Custom properties"**). An axis is **global** when `AttributeId`
links a market attribute (Freestore → Attributes library) or **local** when defined inline. The
Attributes editor offers an "Add store attribute" picker (on all three axis surfaces: edit
"Update Attributes", create-product form, and the create-variants panel); per-variant value
dropdowns resolve a global axis's full unique value set from the library. `AttributeId` is
preserved across every save path (main save, "Update Attributes", create-variants, new product).
The create-variants panel auto-generates the value cross-product, so it caps at 500 combinations
(a warning replaces the preview past that) — for large global libraries, add variants manually.
All three surfaces can **remove** an axis, global included: that detaches it from *this product*
only and leaves the Freestore → Attributes library entry alone, and `_saveOptions` strips the axis
from every existing variant.

**Unset axes**: a variant only stores the axes it actually sets, so an axis added after the variants
existed has no selection on them. The editor shows `— not set —` for those, and clearing an axis
deletes its key rather than persisting an empty `valueName`. Do **not** default the dropdown to the
axis's first library value — it displays a value that was never stored, no change event fires, and
"Save Variant" persists nothing, so the variant table's `—` and the form disagree.

**UI Features**:
- Products with variants display badge showing variant count (e.g., "5 variants")
- Expandable variant list with inline editing for each variant
- Edit variant price, stock quantity, and status individually
- Version information displays at product level (not per-variant)
- Master product fields (price/stock) show "Varies" for variant products

**Validation**:
- **Non-variant products**: Validate master product price and stock quantity
- **Variant products**: Skip master validation, validate each variant's price and stock
- Implemented on both client-side (JavaScript) and server-side (C#)

**Server-side Validation** (CategoryPickerApiController.cs):
```csharp
// For products with variants, skip master product price/stock validation
if (!request.Product.HasVariants)
{
    // Validate master product
    if (request.Product.Price == null || request.Product.Price < 0)
        return BadRequest("Valid price is required");
}
else
{
    // Validate each variant
    if (request.Product.Variants != null && request.Product.Variants.Any())
    {
        foreach (var variant in request.Product.Variants)
        {
            if (variant.Price < 0)
                return BadRequest($"Variant {variant.Sku}: Valid price is required");
        }
    }
}
```

---

## Running the Umbraco Demo

### Prerequisites
- .NET 10 SDK
- The main Freestore API running (see root CLAUDE.md)

### Quick Start

```bash
# From the umbraco folder
cd umbraco

# Build the solution
dotnet build Ukad.Freestore.sln

# Run the sample site
cd sample-site/Ukad.Freestore.Demo
dotnet run
# http://localhost:5000 (or check console output for actual port)
```

### First Run Setup
1. Navigate to http://localhost:5000
2. Umbraco will run the installer (first time only)
3. Login with admin@example.com / Admin123!
4. Go to Settings → Freestore Settings
5. **Connection Tab** - Configure API connection:
   - API Base URL: http://localhost:5180/api/v1
   - Tenant ID: tenant-a
   - Market ID: market-us-east
   - Click "Test Connection" to verify
6. **Defaults Tab** (optional) - Configure document type aliases:
   - Category Page Alias: categoryPage (default)
   - Product Page Aliases: productPage (default; add more rows for additional product content types)
   - Category ID Property Alias: categoryId (default)
   - Only change these if integrating with existing Umbraco sites

---

## Implementation Phases

### Phase 1: Foundation ✅ COMPLETE
- [x] Create plugin project structure
- [x] Implement CommerceSettings model and service (database storage)
- [x] Build Settings Dashboard (Lit component)
- [x] Create CommerceApiClient service
- [x] Implement "Test Connection" functionality
- [x] Basic error handling and logging

**Deliverable**: Admin can configure API settings in Umbraco backoffice

### Phase 2: Content Integration ✅ COMPLETE
- [x] Create Category Picker property editor (Lit component)
- [x] Implement category fetching from API
- [x] Create Store Root, Category Page and Product Page document types and their picker data types: a package migration does it on install (`Migrations/ContentSchemaPackageMigrationPlan.cs`, F19)
- [ ] Build category listing template
- [ ] Basic styling and layout

**Deliverable**: Editors can create category nodes and map to eCommerce categories

### Phase 3: Product Routing ✅ COMPLETE (Core)
- [x] Implement ProductContentFinder
- [ ] Create product detail template
- [x] Add product data fetching by slug
- [x] Handle 404s for non-existent products
- [x] Implement caching strategy

**Deliverable**: Product pages render dynamically with eCommerce data

### Phase 4: Polish & Features
- [x] Add Commerce Dashboard - full "Commerce" backoffice section (Orders, Carts, Discounts, Currencies, Countries, Order Statuses, Property Templates, Tax Classes, Analytics tabs)
- [x] Implement cart integration - real session-based cart + checkout in the sample site, with Nets Easy payments
- [ ] Add image optimization/CDN support
- [ ] Performance optimization and caching
- [x] Documentation and sample site
- [ ] Unit tests

**Deliverable**: Production-ready plugin package

---

## Umbraco 17 Migration Notes

### API Changes from Umbraco 14 → 17

The following API changes were made to ensure compatibility with Umbraco 17:

#### 0. Management API Controller Routing (CRITICAL!)

When using `[MapToApi]` attribute in Umbraco 17, you **must** add an explicit `[Route]` attribute at the controller level:

```csharp
[ApiController]
[MapToApi("freestore")]
[Route("umbraco/management/api/freestore")]  // REQUIRED!
[Authorize(Policy = AuthorizationPolicies.BackOfficeAccess)]
public class CommerceSettingsApiController : ManagementApiControllerBase
{
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings() { ... }
}
```

**Without this**: All endpoints return 404 even though `[MapToApi]` is present.

**Authentication**: Use `UMB_AUTH_CONTEXT` with `consumeContext()` in Lit components for Bearer token authentication:

```javascript
import { UMB_AUTH_CONTEXT } from '@umbraco-cms/backoffice/auth';

constructor() {
  super();
  this.consumeContext(UMB_AUTH_CONTEXT, (authContext) => {
    this._authContext = authContext;
  });
}

async getAuthHeaders() {
  const token = await this._authContext?.getLatestToken();
  return {
    'Authorization': `Bearer ${token}`,
    'Content-Type': 'application/json'
  };
}
```

#### 1. Content Routing API

**Old (Umbraco 14):**
```csharp
var categoryNode = content.GetByRoute(categoryPath);
```

**New (Umbraco 17):**
```csharp
// Inject IDocumentUrlService in constructor
var documentKey = _documentUrlService.GetDocumentKeyByRoute(
    categoryPath,
    culture: null,
    documentStartNodeId: null,
    isDraft: false
);
if (documentKey.HasValue)
{
    var categoryNode = content.GetById(documentKey.Value);
}
```

#### 2. Content Finder Registration

**Old (Umbraco 14):**
```csharp
builder.ContentFinders()
    .InsertBefore<ContentFinderByUrl, ProductContentFinder>();
```

**New (Umbraco 17):**
```csharp
builder.ContentFinders()
    .InsertBefore<ContentFinderByUrlNew, ProductContentFinder>();
```

#### 3. Children Property

**Old (Umbraco 14):**
```csharp
var child = node.Children?.FirstOrDefault();
```

**New (Umbraco 17):**
```csharp
using Umbraco.Extensions;
var child = node.Children().FirstOrDefault();
```

### References

- [Umbraco Forum: GetByRoute Replacement](https://discord-chats.umbraco.com/t/26768105/solved-getbyroute)
- [Umbraco Documentation: IContentFinder](https://docs.umbraco.com/umbraco-cms/17.latest/reference/routing/request-pipeline/icontentfinder.md)
- [GitHub Issue: ContentFinderByUrlAndTemplate](https://github.com/umbraco/Umbraco-CMS/issues/18129)

---

## Technical Specifications

### Modern Umbraco 14 Property Editor (Lit)

**Example: Category Picker Element**

```typescript
// category-picker.element.ts
import { LitElement, html, css, customElement, property, state } from '@umbraco-cms/backoffice/external/lit';
import { UmbElementMixin } from '@umbraco-cms/backoffice/element-api';

@customElement('commerce-category-picker')
export class CommerceCategoryPickerElement extends UmbElementMixin(LitElement) {
    @property({ type: String })
    value?: string;

    @state()
    private _categories: Array<{ id: string; name: string }> = [];

    @state()
    private _loading = false;

    connectedCallback() {
        super.connectedCallback();
        this.loadCategories();
    }

    async loadCategories() {
        this._loading = true;
        try {
            const response = await fetch('/umbraco/backoffice/api/commerce/categories');
            this._categories = await response.json();
        } catch (error) {
            console.error('Failed to load categories:', error);
        } finally {
            this._loading = false;
        }
    }

    handleChange(event: Event) {
        const select = event.target as HTMLSelectElement;
        this.value = select.value;
        this.dispatchEvent(new CustomEvent('property-value-change', {
            detail: { value: this.value }
        }));
    }

    render() {
        if (this._loading) {
            return html`<uui-loader></uui-loader>`;
        }

        return html`
            <uui-select
                .value=${this.value}
                @change=${this.handleChange}
                label="Select Category">
                <option value="">-- Select a category --</option>
                ${this._categories.map(cat => html`
                    <option value=${cat.id}>${cat.name}</option>
                `)}
            </uui-select>
        `;
    }

    static styles = css`
        :host {
            display: block;
        }
    `;
}

declare global {
    interface HTMLElementTagNameMap {
        'commerce-category-picker': CommerceCategoryPickerElement;
    }
}
```

**Manifest Registration** (manifest.ts):

```typescript
import { ManifestPropertyEditorUi } from '@umbraco-cms/backoffice/extension-registry';

const propertyEditors: Array<ManifestPropertyEditorUi> = [
    {
        type: 'propertyEditorUi',
        alias: 'YourBrand.PropertyEditorUi.CategoryPicker',
        name: 'Commerce Category Picker',
        element: () => import('./components/propertyEditors/category-picker.element.js'),
        meta: {
            label: 'Category Picker',
            icon: 'icon-folder',
            group: 'commerce',
            propertyEditorSchemaAlias: 'Umbraco.Plain.String'
        }
    }
];

export const manifests = [...propertyEditors];
```

### Settings Service (.NET)

```csharp
public interface ICommerceSettingsService
{
    Task<CommerceSettings?> GetSettingsAsync();
    Task SaveSettingsAsync(CommerceSettings settings);
    Task<bool> TestConnectionAsync(CommerceSettings settings);
}

public class CommerceSettingsService : ICommerceSettingsService
{
    private readonly IKeyValueService _keyValueService;
    private readonly IHttpClientFactory _httpClientFactory;
    private const string SettingsKeyPrefix = "YourBrand.Commerce.";

    public CommerceSettingsService(
        IKeyValueService keyValueService,
        IHttpClientFactory httpClientFactory)
    {
        _keyValueService = keyValueService;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<CommerceSettings?> GetSettingsAsync()
    {
        var apiBaseUrl = await _keyValueService.GetValueAsync($"{SettingsKeyPrefix}ApiBaseUrl");
        var tenantId = await _keyValueService.GetValueAsync($"{SettingsKeyPrefix}TenantId");
        var marketId = await _keyValueService.GetValueAsync($"{SettingsKeyPrefix}MarketId");
        var apiKey = await _keyValueService.GetValueAsync($"{SettingsKeyPrefix}ApiKey");

        if (string.IsNullOrEmpty(apiBaseUrl))
            return null;

        return new CommerceSettings
        {
            ApiBaseUrl = apiBaseUrl,
            TenantId = tenantId ?? "",
            MarketId = marketId ?? "",
            ApiKey = apiKey ?? ""
        };
    }

    public async Task SaveSettingsAsync(CommerceSettings settings)
    {
        await _keyValueService.SetValueAsync($"{SettingsKeyPrefix}ApiBaseUrl", settings.ApiBaseUrl);
        await _keyValueService.SetValueAsync($"{SettingsKeyPrefix}TenantId", settings.TenantId);
        await _keyValueService.SetValueAsync($"{SettingsKeyPrefix}MarketId", settings.MarketId);
        await _keyValueService.SetValueAsync($"{SettingsKeyPrefix}ApiKey", settings.ApiKey);
    }

    public async Task<bool> TestConnectionAsync(CommerceSettings settings)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.BaseAddress = new Uri(settings.ApiBaseUrl);
            client.DefaultRequestHeaders.Add("X-Tenant-ID", settings.TenantId);
            client.DefaultRequestHeaders.Add("X-Market-ID", settings.MarketId);
            client.DefaultRequestHeaders.Add("X-API-Key", settings.ApiKey);

            var response = await client.GetAsync($"/tenants/{settings.TenantId}/markets");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
```

---

## Caching Strategy

### Why Caching Is Critical

- Reduce API calls to eCommerce backend
- Improve page load times
- Handle high traffic scenarios

### Cache Layers

1. **Memory Cache** (Short-term, per-request)
   - Category lists (5 minutes)
   - Product details (2 minutes)

2. **Distributed Cache** (Optional, for load-balanced setups)
   - Redis or SQL Server cache
   - Shared across web servers

3. **Output Cache** (Page-level)
   - Cache rendered HTML for anonymous users
   - Vary by product ID and query string

### Cache Invalidation

**Options**:
- **Time-based**: Simple TTL (good for MVP)
- **Event-based**: Freestore API sends webhooks when products/categories change
- **Manual**: Admin dashboard button to clear cache

---

## Multi-Tenant Considerations

### Scenario: Multiple Umbraco Sites, One eCommerce Backend

```
Site A (UK Store)           ┐
- Tenant: tenant-uk         │
- Market: market-london     ├──→  Shared Freestore API
                            │
Site B (US Store)           │
- Tenant: tenant-us         │
- Market: market-newyork    ┘
```

**Each Umbraco site** has its own settings (tenant/market) configured in the Settings Dashboard.

---

## Security Considerations

1. **API Key Storage**
   - Never store in web.config or appsettings.json
   - Stored in the Umbraco database (`umbracoKeyValue`) as plain text. **Decision: no encryption**, so
     there is no Data Protection key ring to persist for it. The protection is that it never leaves the
     server: the browser only ever gets `apiKeySet` (`CommerceSettingsDto`), so never return
     `CommerceSettings` from a controller. Whoever can read the database can read the key; use one key
     per site and revoke it in the platform's Admin backoffice if it leaks
   - The photo provider connection string is a separate case: it is still encrypted with Data Protection,
     so *that* value needs a persisted key ring
   - Test Connection with a blank key uses the stored key only for the saved URL, so the stored key
     can't be sent to a URL typed into the form
   - **What Test Connection may reach (F14).** Both `settings/test` and `photo-provider/test` call an
     address taken from the request body, so `Services/OutboundRequestGuard` refuses what has no legitimate
     use: non-http(s) schemes, credentials in the URL, and unspecified/broadcast/multicast and link-local
     addresses (cloud metadata: 169.254.169.254, fe80::/10, fd00:ec2::254). The check also runs where the
     socket opens (after DNS), the test client (`FreestoreApiTest`) never follows a redirect, and
     `settings` save refuses the same URLs. The Azure provider (`Ukad.Freestore.AzureBlob`) points the storage SDK at a guarded transport
     and checks the endpoint its connection string resolves to (`BlobEndpoint`, `EndpointSuffix`).
     **Loopback and private ranges stay allowed on purpose**: the API normally sits on the private network
     (default `http://localhost:5180`, a service name in a cluster). Failures return a generic message; the
     detail goes to the log, never to the caller
   - Consider Azure Key Vault for production

2. **Backoffice Authorization**
   - Every controller keeps `BackOfficeAccess` as the floor, and **every action names exactly one tier on
     itself**: `[Authorize(Policy = CommerceAccess.X)]` (`Security/CommerceAccess.cs`). The Commerce
     section being visible only to Administrators is not protection; the endpoints check it.
     - `Admin` (Administrators group): plugin settings save/test, photo provider save/test, payment
       provider writes, active provider, surcharges, order status after payment, and reading a stored
       payment secret
     - `Commerce` (the `freestore.section` section): orders, carts, discounts, order statuses,
       currencies, countries, tax classes, attribute presets, the (masked) payment provider list
     - `Content` (Content section): what editors use on product pages: categories, products, photo
       list and upload
     - `ContentOrCommerce`: `markets`, `GET attributes`, `GET property-templates` (read by both)
     - `BackOffice`: reads with nothing secret: `GET settings` (no key), `settings/defaults`,
       `photo-provider/settings`
   - The section tiers read the user's allowed sections through `IAuthorizationHelper`, as Umbraco's own
     section policies do (their handler is internal), so removing a section from a group applies on the
     next request, not when the token expires
   - A new action must name a tier: `CommerceAccessCoverageTests` fails until it does, and again until
     its row in the table says which. Note the plugin has no tenant check (one API key serves every
     backoffice user, D03 has no key roles), so these tiers are the only thing deciding who may use it

3. **Frontend Security**
   - Don't expose API keys to client-side JavaScript
   - All API calls proxied through Umbraco backend

---

## Testing Strategy

### Unit Tests
- CommerceSettingsService
- CommerceApiClient
- ProductContentFinder routing logic

### Integration Tests
- Settings CRUD operations
- API communication with Freestore API
- Category picker data loading

### E2E Tests (Manual/Automated)
- Create category node in Umbraco
- Select eCommerce category from picker
- View category listing page
- Navigate to product detail page
- Verify product data displays correctly

---

## Distribution & Installation

### Marketplace listing

`umbraco-marketplace.json` at the repository root is the optional listing file for the Umbraco Marketplace (category
`Commerce`, `PackageType: Package`, free). Marketplace reads it from the folder `PackageProjectUrl` points at, which is
the root of the repository's **default branch**, so it only takes effect once it is there. It is checked against
https://marketplace.umbraco.com/umbraco-marketplace-schema.json (unknown keys are rejected) and by the validator at
https://marketplace.umbraco.com/validate. `PackageType` is `Package`, not `Integration`: the API is self-hosted, and
Integration means a service the customer has an account with.

**Screenshots** live in `umbraco/docs/marketplace/` (1440 px wide PNGs of the sample site with the demo data) and are
listed by their `raw.githubusercontent.com/.../main/...` URL, because the schema only accepts absolute `http(s)` URLs.
So they, like the file itself, only show once the repository is **public** and the change is on `main`.
`MarketplaceListingTests` fails when a screenshot file is renamed or moved without updating the JSON, or a `*Url`
value is not absolute. To retake them: run the API (Development, demo data) and the sample site, build the content
tree from `umbraco/docs/SAMPLE-CONTENT.md`, and use an `en-US` browser, or prices render as `199,99`.

### NuGet Package

```bash
dotnet add package Ukad.Freestore
# Only for product photos in Azure Blob Storage; NuGet picks a core version the add-on accepts
dotnet add package Ukad.Freestore.AzureBlob
```

### Releasing to NuGet

`.github/workflows/ci-umbraco.yml` publishes one package to nuget.org per tag (F34): `umbraco-v<version>` pushes
`Ukad.Freestore`, `umbraco-azureblob-v<version>` pushes `Ukad.Freestore.AzureBlob`. Every run builds, tests, packs and
smoke-tests both (the add-on against the core of that commit), so a core change that breaks the add-on fails CI even
though it is not released. On a tag `check-release` also refuses a version that differs from that package's
`<Version>`, a commit not on `main`, and, for the add-on, a core in the commit that is not on nuget.org yet. Only when all
jobs pass does `publish` push that package from the `nupkg` artifact the run produced (`--skip-duplicate`, so a rerun is
harmless). A tag run is never cancelled by a newer one. A published version can't be
deleted, only unlisted, and its metadata and icon can't be changed, so a new version is the only way to fix one.

**Releasing a version:**

1. **Core:** bump the version in `plugin/Ukad.Freestore/Ukad.Freestore.csproj` and
   `plugin/Ukad.Freestore/wwwroot/umbraco-package.json` (`PackageVersionTests` fails if they differ), rewrite its
   `<PackageReleaseNotes>`, merge to `main`, then `git tag umbraco-v1.0.1 <commit on main> && git push origin umbraco-v1.0.1`.
   A new **major** also needs the add-on's range moved and an add-on release (`PackageVersionTests` fails until then).
2. **Add-on**, only when its own code changed: bump `<Version>` in `plugin/Ukad.Freestore.AzureBlob/Ukad.Freestore.AzureBlob.csproj`,
   rewrite its `<PackageReleaseNotes>`, merge, then `git tag umbraco-azureblob-v1.0.1 <commit on main>` and push it. It will
   need the core version that is on `main` or later, so that core must be on nuget.org first (`check-release` refuses
   otherwise, and refuses a stable add-on built with a prerelease core).
3. Approve the `nuget` environment's deployment in the run, if reviewers are required there.

**Prereleases** (`1.1.0-rc.1`, tag `umbraco-v1.1.0-rc.1`) go through the same steps. A stable add-on can't be built
with a prerelease core. nuget.org hides them unless asked
for (`dotnet add package Ukad.Freestore --prerelease`, or `--version 1.1.0-rc.1`), so a version can be tried from
nuget.org itself before the stable one is released.

**Numbering.** The public numbering starts at `1.0.0` (both packages). The two previews were published as
`1.6.21-rc.1` and `1.6.21-rc.2`, a number carried over from the project's internal history. NuGet ranks them above
`1.0.0` for anyone asking for prereleases, so they are unlisted on nuget.org.

**By hand** (before Trusted Publishing is set up): run `ci-umbraco.yml` on `main` (Actions → Run workflow), download its
`nupkg` artifact and upload the package being released at nuget.org → Upload (the core first, when both are). Use the artifact rather than a
local pack: it passed the smoke test, and the commit it records is on `main`. Don't rewrite `main` after a release: the
package names that commit as its source, permanently.

**One-time setup** (no API key is stored anywhere: Trusted Publishing exchanges GitHub's OIDC token for a nuget.org key
that lasts an hour):

- **nuget.org:** an account, ideally a UKAD organisation that owns the packages. Under the account name → Trusted
  Publishing, add a policy owned by that organisation: repository owner `ukad-group`, repository `ukad-umbraco-freestore-plugin`,
  workflow file `ci-umbraco.yml` (file name only), environment `nuget` (it also runs on PRs, so the environment is
  what keeps the key to the `publish` job; renaming the file means updating the policy). For a **private** repository the policy
  is only temporarily active for 7 days and becomes permanent with the first successful publish, so create (or
  restart) it just before the first release.
- **GitHub:** an environment named `nuget` (Settings → Environments; add required reviewers to approve each push by
  hand) with the secret `NUGET_USER` = the nuget.org profile name (not the email).
- **Before the first public release:** the repository should be public. The package's project and repository URLs, the
  Marketplace documentation link and screenshots all point at it (see Marketplace listing).

### Installation Steps

1. Install NuGet package
2. Restart Umbraco site
3. Navigate to Settings → Freestore Settings
4. Configure API connection
5. Test connection
6. Document types and picker data types are created on the first start (package README → Content setup)
7. Start building content tree

---

## Future Enhancements

### Phase 2 Features (Post-MVP)
- [x] Cart management UI in backoffice - Carts tab in the Commerce Admin dashboard: real persisted
      carts from `GET /api/v1/carts`, server-side paging + search (session id / product name), and a
      read-only cart detail view. Read-only on purpose — a cart belongs to a shopper's session, so the
      backoffice observes it rather than editing it.
- [x] Order dashboard - Orders/Analytics tabs in the Commerce Admin dashboard (charts still basic)
- [ ] Product search integration
- [ ] Multi-language support
- [ ] Variant picker property editor
- [ ] Stock level indicators
- [ ] Price rule visualization

### Advanced Features
- [ ] Real-time inventory sync
- [ ] Webhook handlers for product updates
- [ ] Automated category tree sync
- [ ] A/B testing integration
- [ ] Personalization engine
- [ ] Analytics integration

---

## Questions & Decisions Log

### Q: Should categories auto-sync from Freestore API?
**Decision**: No, manual for MVP. Editors create category nodes and map them. Auto-sync can be Phase 2.

### Q: How to handle product images?
**Decision**: Fetch from Freestore API (via CDN URLs). Don't duplicate in Umbraco Media Library.

### Q: What if product doesn't exist?
**Decision**: ProductContentFinder returns false → Umbraco shows 404 page.

### Q: Support for product variants?
**Decision**: Phase 2. MVP assumes simple products only.

---

## Development Workflow

### Umbraco-Specific Testing

Before committing Umbraco plugin changes:

1. **Build the plugin and run its tests**
   ```bash
   cd umbraco/plugin/Ukad.Freestore
   dotnet build
   cd ../Ukad.Freestore.Tests
   dotnet test    # CommerceApiKeyTests (no key in GET settings, test-connection rules), CommerceAccessCoverageTests + SectionAccessPolicyTests (who may call which endpoint), PackageVersionTests (the `version` in `wwwroot/umbraco-package.json` must equal the csproj `<Version>`: bump both), ProductContentFinderTests (product URL routing)
   ```

   `ProductContentFinderTests` fake Umbraco's routing and content cache. Umbraco's friendly extensions (`Value()`,
   `Root()`, ...) read their services once, in a static initializer, from `StaticServiceProvider`, so the tests that
   need them join the `StaticServiceProviderCollection`, which installs that provider once; each test points its value
   fallback at its own fake site. The single-segment branch (`/prod-3`) is covered only up to where it walks the tree.

   CI (`.github/workflows/ci-umbraco.yml`) runs the same build and tests on every PR touching `umbraco/**`, plus `dotnet list package --vulnerable` and a `dotnet pack` of both packages with a contents check (README and icon in each, no schema JSON files, no `Azure.*` dependency in `Ukad.Freestore`, the add-on depending on this build's `Ukad.Freestore`). On an
   `umbraco-v*` tag the same workflow publishes that `nupkg` artifact to nuget.org (see Releasing to NuGet).
   A second job, `package-smoke-test`, runs `umbraco/scripts/smoke-test-package.sh` on the packed `.nupkg`: it makes a
   new site from Umbraco's own template (at the package's minimum Umbraco version), installs the package from the
   folder, starts it unattended on SQLite and checks the web assets, the Management API, both migrations, routing
   under published content, an error-free log and the photo providers. It runs twice: the core alone (no provider,
   no `Azure.Storage.*.dll` in the site) and with `SMOKE_ADD_ON=1`, which also installs `Ukad.Freestore.AzureBlob`
   from the same folder (the `azure-blob` provider is registered). It sends no requests until start-up is done: on
   SQLite a request that writes during a first start can hang Umbraco itself (`SQLITE_BUSY_SNAPSHOT`). For the same
   reason a migration of ours that reads and then writes takes a write lock first
   (`AddCommerceSectionToAdminGroupMigration`). Run it locally the same way:
   `dotnet pack ... --output /tmp/nupkg && umbraco/scripts/smoke-test-package.sh /tmp/nupkg` (about three minutes;
   it removes that package version from your NuGet cache first, so a rebuilt package is never shadowed).

2. **Test in the sample site**
   ```bash
   cd ../../sample-site/Ukad.Freestore.Demo
   dotnet run
   # Navigate to http://localhost:5000 and test functionality
   ```

3. **Verify backoffice components**
   - Test Settings Dashboard (Settings → Freestore Settings)
   - Test Category Picker property editor
   - Test Products Workspace View
   - Check browser console for errors

**Git Workflow**: See the main [AGENTS.md](../AGENTS.md#git-workflow) for the project-wide Git Commit & Push Policy.

---

## Resources & References

- [Umbraco 14 Documentation](https://docs.umbraco.com/umbraco-cms/fundamentals/backoffice/extension-types)
- [Lit Web Components](https://lit.dev/)
- [Umbraco Property Editors](https://docs.umbraco.com/umbraco-cms/extending/property-editors)
- [Content Finders](https://docs.umbraco.com/umbraco-cms/reference/routing/request-pipeline/icontentfinder)

---

## Contact & Collaboration

This is an evolving document. As implementation progresses, update this file with:
- Actual code samples
- Lessons learned
- Architecture refinements
- Performance metrics

**Next Steps**: Begin Phase 1 implementation when ready.

---

**Document Version**: 1.0
**Status**: Planning / Architecture Design
**Next Review**: After Phase 1 completion
