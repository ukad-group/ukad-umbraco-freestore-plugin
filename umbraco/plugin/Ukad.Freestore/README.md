# Freestore for Umbraco

**Freestore - free eCommerce plugin for Umbraco.** Run your shop from Umbraco 17 on top of the [Freestore](https://github.com/ukad-group/ukad-umbraco-freestore-plugin) API.
Products, prices, stock, orders and payments live in the platform. Umbraco handles your content tree, page rendering and the day-to-day backoffice work.

What you get in Umbraco:

- **Freestore section**: Orders (with an advanced filter), Carts, Discounts and Analytics. Per-store options: Currencies, Countries, Order Statuses, Payment Providers, Product Attributes, Property Templates and Tax Classes.
- **Freestore Settings dashboard** (Settings section): API connection, document type aliases, product image crop and focal point, and optional external photo storage.
- **Property editors**: Store Picker, Category Picker, Product Picker and Products By Category.
- **eCommerce tab** on product pages: edit the linked product (details, pricing, stock, images, variants) without leaving Umbraco. Every save creates a new product version in the platform.
- **Product URL routing** under your category pages.
- **A typed API client** (`ICommerceApiClient`) for your storefront: catalog, cart, orders and payments.

---

## Contents

- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Installation](#installation)
- [Configuration](#configuration)
- [Content setup](#content-setup)
- [Rendering pages](#rendering-pages)
- [URL routing](#url-routing)
- [Cart, checkout and payments](#cart-checkout-and-payments)
- [Backoffice](#backoffice)
- [Caching](#caching)
- [Developer reference](#developer-reference)
- [Security](#security)
- [Known limitations](#known-limitations)
- [Troubleshooting](#troubleshooting)
- [Uninstalling](#uninstalling)
- [Support and license](#support-and-license)

---

## How it works

```
Browser ──► Umbraco site (this package) ──► Freestore API          ◄── payment provider
            content tree, templates,          catalog, stores, carts,      (webhooks)
            backoffice UI, URL routing         orders, payments
```

- The Umbraco **server** calls the API. Visitors' browsers never receive the API key.
- An Umbraco site connects to **one tenant**. A **store** (a market in the platform) is chosen in the content tree with the Store Picker, so one site can serve several stores.
- You create content nodes for stores, categories and products and link each one to the platform with a picker. Product data itself is never copied into Umbraco.

## Requirements

| Requirement | Notes |
|---|---|
| Umbraco CMS 17 | The package requires 17.8.2 or later, and below 18. The sample site runs 17.8.2. |
| .NET 10 | Required by Umbraco 17. Run the site on runtime 10.0.16 or later, which has the December 2026 security fixes. |
| Freestore API | A running instance your Umbraco **server** can reach. You host it yourself; it is open source and starts with one `docker compose` command. See the [self-hosting guide](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/blob/main/docs/SELF-HOSTING.md). |
| Public API URL (for payments) | Payment providers confirm payments through webhooks to the API. The API must be reachable from the internet, with `Payments:PublicBaseUrl` set in its configuration. |
| Tenant ID and API key | You create them on your own API (see [Getting your credentials](#getting-your-credentials)). |

## Installation

```bash
dotnet add package Ukad.Freestore
```

Build and restart the site. The package registers itself through an Umbraco composer, so you don't need to change `Program.cs`.

To keep product photos in **Azure Blob Storage**, also install the optional add-on. It has its own version numbers and works with every Ukad.Freestore version its dependency allows, so NuGet picks a matching pair for you. Without it the package doesn't bring in the Azure SDK.

```bash
dotnet add package Ukad.Freestore.AzureBlob
```

On first start, a one-time migration gives the **Administrators** user group access to the new **Freestore** section. To give other groups access, go to **Users → User Groups** in the backoffice.

## Configuration

### Getting your credentials

On your own API instance (the [self-hosting guide](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/blob/main/docs/SELF-HOSTING.md) walks through it with copy-paste commands):

1. Create a tenant and a store, and note the **Tenant ID**.
2. Create an API key for this site, either with the API (`POST /api/v1/admin/tenants/{tenantId}/api-keys`) or on a market's API keys page in the Admin backoffice (`/admin/markets/{marketId}/api-keys`). **The key is shown only once.** Copy it right away.

Use a separate key for each Umbraco environment (development, staging, production).

### Freestore Settings dashboard

In the backoffice, go to **Settings → Freestore Settings**.

**Connection tab**

| Field | Required | Description |
|---|---|---|
| API Base URL | Yes | The API address including the version path, for example `https://api.example.com/api/v1`. |
| Tenant ID | Yes | For example `tenant-a`. |
| API Key | In practice, yes | The reference API requires a key for catalog requests. It goes straight into the database and is never shown again: the field stays empty once a key is saved. Leave it blank when saving to keep the saved key, or type a new one to replace it. |

Click **Test Connection** to check the values in the form. On success it lists the tenant's markets. Then click **Save Settings**. Testing does not save anything. With the API Key field blank, the test uses the saved key, but only while the API Base URL is still the saved one. If you changed the URL, type the key again to test it. The address must be an `http` or `https` URL without a user name or password. Link-local addresses such as `169.254.169.254` (cloud metadata) are refused, and a redirect is not followed.

**Defaults tab**

Only change these if your document types use other aliases.

| Field | Default | Used for |
|---|---|---|
| Category Page Alias | `categoryPage` | Document type of category nodes. |
| Product Page Aliases | `productPage` | One or more document types treated as product pages. They get the eCommerce tab. |
| Category ID Property Alias | `categoryId` | Property holding the platform category ID. |
| Store ID Property Alias | `storeId` | Property holding the store (market) ID. It is resolved up the tree. |
| Product ID Property Alias | `productId` | Property holding the platform product ID. |

**Images tab**

- Turn the focal-point picker on or off for product images.
- Set one crop preset (width × height). It is applied to every product image picked from the Umbraco media library.

**Photo Provider tab** (optional)

Store product photos in an external store instead of the media library. Providers come as separate packages: for **Azure Blob Storage**, install `Ukad.Freestore.AzureBlob` (see [Installation](#installation)). The list shows the providers installed on the site; with none installed, the tab says so. Choose the provider and enter a connection string and a container name.

The connection string is encrypted with ASP.NET Core Data Protection and is never sent back to the browser, like the API key on the Connection tab. If your hosting doesn't persist the Data Protection key ring (for example containers or load-balanced servers without shared keys), the stored connection string becomes unreadable after a restart and must be entered again.

> All settings are stored in the database of each Umbraco installation (the `umbracoKeyValue` table, keys starting with `Freestore.`). Deployment tools don't carry them between environments, so configure each environment separately.

## Content setup

On the first start after installation, the package creates the data types and document types below. If `Umbraco:CMS:Unattended:PackageMigrationsUnattended` is `false`, it waits until you run it from **Packages → Installed → Freestore → Run pending package migrations**.

It adds only what is missing and changes nothing that already exists:

- A data type that already uses the picker is reused.
- A document type is skipped if its alias from the **Defaults** tab already exists. The Store Root is also skipped if any document type already has the `storeId` property.
- No templates are created. Add your own (see [Rendering pages](#rendering-pages)).

The created items get the same keys on every site, so deployment tools match them across environments. If the setup fails, the error is logged, the site starts as usual, and the setup runs again on the next start. To create the schema by hand, follow the tables below.

### 1. Data types

In **Settings → Data Types**, one data type for each property editor:

| Data type | Property editor | Stores |
|---|---|---|
| Store Picker | **Store Picker** | A market ID, for example `market-1`. |
| Category Picker | **Category Picker** | A category ID, for example `cat-1`. |
| Product Picker | **Product Picker** | A product ID, for example `prod-1`. |

### 2. Document types

Each picker property is in a **Commerce** group and is not mandatory.

| Document type | Alias | Properties | Allowed children | Allow at root |
|---|---|---|---|---|
| Store Root | `storeRoot` | `storeId` (Store Picker) | Category Page | Yes |
| Category Page | `categoryPage` | `categoryId` (Category Picker), plus your own content properties | Category Page, Product Page | No |
| Product Page | `productPage` | `productId` (Product Picker), plus your own content properties | — | No |

Give each document type a template (see [Rendering pages](#rendering-pages)).

### 3. Content tree

```
Downtown Store            (Store Root → market-1)
├── Electronics           (Category Page → cat-1)
│   ├── Watches           (Category Page → cat-1-1-1)
│   │   └── Smart Watch   (Product Page → prod-2)
│   └── 4K Webcam         (Product Page → prod-3)
└── Clothing              (Category Page → cat-2)
```

A new store has no categories or products yet. Create them with the **+** button next to the Category Picker and the Product Picker; it shows while nothing is selected. Save a new category page before you use its **+**, so that the picker knows which store the page belongs to. Then set the product's stock, description, images and variants on its **eCommerce** tab.

- **Keep the store node as the only root node.** With several root nodes, Umbraco adds the root's name to every URL (`/downtown-store/electronics/` instead of `/electronics/`).
- **Store resolution.** Every node finds its store by walking up the tree to the nearest `storeId`. For several stores, give each branch its own Store Root.
- **Product pages.** The Product Picker lists the products of the parent category, including on a page you are still creating: pick the product and **Save and publish** once. If the picker shows *"Save and publish this page first"* (for example when you edit inside a Block List overlay), save the page once and it loads.

## Rendering pages

The package handles routing and data access. **You own the markup.**

The [sample site](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/tree/main/umbraco/sample-site/Ukad.Freestore.Demo) is a full working example with:

- `StoreRootController`, `CategoryPageController` and their views;
- a category navigation tree, breadcrumbs and a product page with gallery and variants;
- `/cart` and `/checkout` with real payments.

A minimal `categoryPage` template:

```cshtml
@using Ukad.Freestore.Models
@using Ukad.Freestore.Services
@using Umbraco.Cms.Core.Models.PublishedContent
@using Umbraco.Extensions
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage
@inject ICommerceApiClient CommerceApi
@inject IProductImageUrlHelper ImageUrls
@{
    // Set by the package when the URL is /{category path}/{productId}
    var product = Context.Items["ProductData"] as Product;

    // The store this page belongs to (nearest storeId up the tree)
    var storeId = Model.Value<string>("storeId", fallback: Fallback.ToAncestors);
}

@if (product != null)
{
    <h1>@product.Name</h1>
    <p>@product.Price @product.Currency</p>

    @foreach (var image in product.Images)
    {
        <img src="@ImageUrls.CropUrl(image)" alt="@(image.AltText ?? product.Name)" />
    }

    <div>@product.Description</div>
}
else
{
    var categoryId = Model.Value<string>("categoryId");
    var result = await CommerceApi.GetProductsAsync(categoryId!, pageSize: 24, marketId: storeId);

    <h1>@Model.Name</h1>
    <ul>
        @foreach (var p in result.Products)
        {
            <li><a href="@(Model.Url().TrimEnd('/') + "/" + p.Id)">@p.Name</a></li>
        }
    </ul>
}
```

A `productPage` template reads the linked product:

```cshtml
@{
    var productId = Model.Value<string>("productId");
    var product = string.IsNullOrEmpty(productId) ? null : await CommerceApi.GetProductAsync(productId);
}
```

`IProductImageUrlHelper.CropUrl(image)` applies the configured crop and focal point to media-library images. It returns external image URLs unchanged.

## URL routing

| URL | What is rendered |
|---|---|
| `/electronics/` | The category page, through normal Umbraco routing. |
| `/electronics/watches/smart-watch/` | A Product Page node, through normal Umbraco routing. |
| `/electronics/{productId}` | The product, rendered by the **Electronics** category page's template with product context. No product node is needed. |
| `/{productId}` | A single-segment product URL. It is rendered on the category page linked to the product's category, or on the first category page found. |

How it decides:

1. If Umbraco has a published page at the full path (a category page, a Product Page or any other page), Umbraco renders it as usual. A page always wins over a product with the same ID or slug, so a Product Page can be named after its product.
2. Otherwise, if the parent path is a category page, the last segment is looked up in the API as a product ID, then as a slug.
3. If the API has no such product, the package steps aside and normal Umbraco routing continues.

Slugs are unique per store, so a `/{category}/{slug}` link works as long as the API is the reference API (or one with `GET /products/by-slug/{slug}`).

## Cart, checkout and payments

The package has no storefront UI for cart and checkout. It gives you the API calls, and the sample site shows how to wire them.

1. **Cart.** Use `GetCartAsync`, `AddCartItemAsync`, `UpdateCartItemAsync`, `RemoveCartItemAsync` and `ClearCartAsync`. Carts are keyed by a session ID you choose, and the store is passed as `marketId`.
2. **Order.** `CreateOrderAsync` turns the cart into an order. Re-submitting checkout with `UpdateOrderAsync` rebuilds the same unpaid order instead of creating a duplicate.
3. **Payment.** `CreatePaymentAsync(orderId)` starts a payment with the store's active provider. Redirect the shopper to the hosted payment page it returns.
4. **Confirmation.** The provider calls the API's webhook, and the **webhook** marks the order as paid. When the shopper returns to your Continue URL, re-read the order: a return alone is not proof of payment. Then empty the cart with `ClearCartAsync`: the API keeps the cart after the order is created, so an unpaid order can be re-submitted from it.

**Payment providers** are configured per store in **Freestore → Payment Providers**:

- credentials and test mode;
- Continue, Cancel and Error URLs (absolute);
- optional surcharges;
- which order status a paid order moves to.

Secret values are masked in the list. **Nets Easy** is currently the only built-in provider.

## Backoffice

**Freestore section**

| Area | What you can do |
|---|---|
| Orders | Browse and filter (customer, order number, payment status, dates, properties, SKUs), view details and change status. |
| Carts | Browse active carts and view their contents. |
| Discounts | Create, edit and delete discounts. |
| Analytics | Order counts by status, pending orders (pending and processing), and revenue and average order value from completed orders. Worked out by the API over every order of the store, so the API must have `GET /api/v1/orders/stats`. |
| Currencies, Countries, Tax Classes | Per-store commercial settings. |
| Order Statuses | Per-store statuses with colours. Deleting a status that is in use asks where its orders should move. |
| Payment Providers | See above. |
| Product Attributes, Property Templates | Variant axes and the custom fields that appear on every product. |

**eCommerce tab**

The eCommerce tab appears only on document types listed in **Product Page Aliases**. It edits the product linked through `productId`. Each save creates a new product version, recorded with the editor's email and a change note. Save a new product page once before its products load.

## Caching

The package uses in-memory caching on each Umbraco server.

| Data | Cached for |
|---|---|
| Categories | 5 minutes |
| Product details | 2 minutes |
| Product URL lookups (routing) | 30 seconds |

Saving a product in the eCommerce tab clears that product's caches right away and publishes a `FreestoreCatalogChangedNotification`. Other changes, including those made in the platform's own Admin backoffice, show up when the cache expires. In a load-balanced setup, each server keeps its own cache.

## Developer reference

### `ICommerceApiClient`

Inject `Ukad.Freestore.Services.ICommerceApiClient` (registered as scoped). It uses the API URL, tenant and key from Freestore Settings. Most methods take an optional `marketId`: pass the page's `storeId` so the call targets the right store.

| Area | Methods |
|---|---|
| Stores | `GetMarketsAsync` |
| Catalog | `GetCategoriesAsync`, `GetCategoryAsync`, `GetProductsAsync`, `GetCategoryProductsPagedAsync`, `GetAllProductsAsync`, `GetProductAsync`, `GetProductBySlugAsync`, `CreateProductAsync`, `UpdateProductAsync`, `DeleteProductAsync` |
| Cart | `GetCartAsync`, `AddCartItemAsync`, `UpdateCartItemAsync`, `RemoveCartItemAsync`, `ClearCartAsync` |
| Orders and payments | `CreateOrderAsync`, `UpdateOrderAsync`, `GetOrderAsync`, `GetOrdersAsync`, `UpdateOrderStatusAsync`, `CreatePaymentAsync` |
| Store options | Currencies, countries, tax classes, shipping methods, discounts, order statuses, attributes and property templates (`Get…Async` / `Update…Async`) |

**Error handling:**

- Read methods return `null` or an empty result when the API fails or settings are missing. They don't throw.
- Several write methods return a `(result, error)` tuple with the API's error message.
- Check the Umbraco log when data is unexpectedly empty.

### Other services and hooks

| Type | Purpose |
|---|---|
| `IProductImageUrlHelper` | `CropUrl(ProductImage)` returns a crop and focal-point URL for media-library images. |
| `FreestoreCatalogChangedNotification` | Published after a product is updated through the eCommerce tab. Handle it with `INotificationAsyncHandler<FreestoreCatalogChangedNotification>` to clear your own caches. |

### Product context on product URLs

When a product URL under a category page is matched, the package sets these `HttpContext.Items`:

| Key | Type | Value |
|---|---|---|
| `IsProductPage` | `bool` | `true` |
| `ProductSlug` | `string` | The last URL segment. |
| `ProductData` | `Ukad.Freestore.Models.Product` | The product fetched from the API. |
| `StoreId` | `string` | The resolved store, when one is set up the tree. |

## Security

**Recommendations**

- Use an `https://` API Base URL. The key is sent in the `X-API-Key` header.
- Use one API key per environment and per site, and revoke it in the platform's Admin backoffice if it leaks.
- Grant the Freestore section and the Administrators group deliberately (see [Who can do what](#who-can-do-what)).
- The API key is stored in the Umbraco database as plain text and is never sent to the browser, so restrict database access accordingly.
- Persist the ASP.NET Core Data Protection key ring in production. It protects the photo provider connection string. Without it the connection string becomes unreadable after a restart and has to be entered again.

### Who can do what

The package checks access on the server, not only in the interface. What a backoffice user can call depends on their user groups:

| Needs | Allows |
|---|---|
| Administrators group | Freestore Settings (save and test), photo provider settings, setting up payment providers, reading a stored payment secret |
| Freestore section | Orders (including customer details), carts, discounts, order statuses and the store options (currencies, countries, tax classes, attributes, property templates). Payment providers are listed without their secrets |
| Content section | What editors use on product pages: the pickers and the eCommerce tab (products, categories, photos) |

The Freestore section is added to the Administrators group the first time the site starts. To let someone manage orders and discounts without letting them change payment setup, add the section to a group of their own instead of making them an administrator. A user who edits products needs the Content section, not the Freestore section.

A user without the right access gets `403` from the endpoint; the interface does not hide the buttons they can't use.

To report a vulnerability, follow the [security policy](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/blob/main/SECURITY.md). Please do not open a public issue.

## Known limitations

- **Lookups by ID are not store-scoped.** A product or category ID resolves under any category page, regardless of the store branch.
- **Product Picker in a Block List overlay.** On a page being created inside an overlay the picker may ask you to save once first.
- **Single-segment product URLs** search the content tree starting from the node at `/`, `/shop`, `/products` or `/store`.
- **Culture-invariant routing.** Culture-specific URLs are not supported.
- **One built-in payment provider** (Nets Easy) and **one external photo store** (Azure Blob Storage, as the `Ukad.Freestore.AzureBlob` add-on).
- **English only.** The backoffice UI is not localized.

## Troubleshooting

| Symptom | What to check |
|---|---|
| Test Connection shows `404` | The **Tenant ID** doesn't exist, or the **API Base URL** is wrong. It must end with `/api/v1`. |
| Test Connection shows `403` | The API key belongs to a different tenant. |
| Test Connection shows `401` | The API key is missing, revoked or mistyped. |
| Test Connection fails with a connection error | The Umbraco **server** can't reach the API. Check DNS, firewall and TLS from the server, not from your browser. |
| Store Picker or Category Picker is empty | Connection settings not saved. Check the Umbraco log for API errors. |
| Product Picker says *"Save and publish this page first"* | The picker can't find the page or its parent category page yet. Save and publish the page once, then pick the product. |
| Product Picker says *"Failed to load products. Please check Freestore Settings."* | The Umbraco server could not read the product list from the API. Check **Freestore Settings** and the Umbraco log. |
| No eCommerce tab on a product page | The document type alias is not listed in **Product Page Aliases**. |
| Freestore section is missing | Your user group doesn't have the section. Add it in **Users → User Groups**. |
| Orders stay unpaid after a successful payment | The provider can't reach the API webhook. Check `Payments:PublicBaseUrl` on the API and that the URL is reachable from the internet. |
| Photo provider stops working after a restart | The Data Protection key ring isn't persisted. Re-enter the connection string and persist the keys. The Umbraco log says which value could not be decrypted. |
| Product URL returns 404 | The parent node isn't a category page, its category property is empty, the product's slug or ID in the link is wrong or belongs to another store, or the product doesn't exist. |
| Backoffice changes made in the platform don't show | Wait for the cache to expire (up to 5 minutes) or restart the site. |

## Uninstalling

1. Change or delete the data types that use the package's property editors, and remove those properties from your document types.
2. Remove the **Freestore** section from any user groups that have it.
3. Remove the package, and the Azure Blob add-on if you installed it (set **Photo Provider** to None and save first):

   ```bash
   dotnet remove package Ukad.Freestore.AzureBlob
   dotnet remove package Ukad.Freestore
   ```

4. Optional: delete the stored settings, which are the rows in `umbracoKeyValue` whose key starts with `Freestore.`.

Your data in the Freestore API isn't affected.

## Support and license

- Issues and questions: [GitHub issues](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/issues)
- Source code and sample site: [github.com/ukad-group/ukad-umbraco-freestore-plugin](https://github.com/ukad-group/ukad-umbraco-freestore-plugin)
- License: [Apache License 2.0](https://github.com/ukad-group/ukad-umbraco-freestore-plugin/blob/main/LICENSE)

Built by [UKAD](https://ukad-group.com).
