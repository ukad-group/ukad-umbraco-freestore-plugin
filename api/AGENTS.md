# API Backend Guide

## Overview

ASP.NET Core Web API backend for Freestore. Serves both admin backoffice and showcase website.

**Port**: http://localhost:5180

## Purpose

- **Full-featured backend** - SQLite database with Entity Framework Core
- **Contract reference** - Defines API contracts
- **Cross-platform** - Used by React admin + ASP.NET showcase
- **Production-ready patterns** - Swap SQLite for SQLServer when scaling

## Context Modules

Claude Code supports `/ctx-*` commands; Codex should open the matching `.claude/commands/*.md` file.

- **`/ctx-products`** - Product catalog implementation details (`.claude/commands/ctx-products.md`)
- **`/ctx-orders`** - Orders and cart implementation details (`.claude/commands/ctx-orders.md`)
- **`/ctx-rbac`** - Role-based access control details (`.claude/commands/ctx-rbac.md`)
- **`/ctx-tenants`** - Tenant and market management details (`.claude/commands/ctx-tenants.md`)

## Tech Stack

- ASP.NET Core 10.0 Web API
- C# 14
- **SQLite database with Entity Framework Core** (persistent storage)
- CORS enabled for localhost
- Swagger/OpenAPI (auto-generated)

## Quick Start

```bash
cd Freestore.Api
dotnet run
# http://localhost:5180

# View Swagger docs
# http://localhost:5180/swagger
```

## Project Structure

```
/api/
  Freestore.sln                     # Solution file

  /Freestore.Data/                  # Data Access Layer (separate project)
    /Entities/                  # Domain entities
      Product.cs, Category.cs, Order.cs, Cart.cs, Discount.cs,
      Tenant.cs, Market.cs, ApiKey.cs, OrderStatus.cs, User.cs
    /ValueObjects/              # Nested types organized by domain
      /Common/                  # Address, Country
      /Product/                 # ProductVariant, VariantOption, CustomProperty
      /Order/                   # OrderItem, CustomerInfo
      /Cart/                    # CartItem
      /Tenant/                  # TenantSettings, MarketSettings, CustomPropertyTemplate,
                                 # ShippingMethod, LeasingPeriod
      /ApiKey/                  # ApiKeyListItem
    FreestoreDbContext.cs           # EF Core DbContext with JSON column support
    DataStore.cs                # Data access layer (uses EF Core)
    DatabaseSeeder.cs           # Demo data seeding (opt-in, see Seeding) and startup upgrades
    SeedOptions.cs / PublicSeedKeys.cs  # What may be seeded; the public demo keys (seeded and swept from one list)
    /Encryption/                # ISecretProtector + AES-256-GCM: encrypts MarketSettings.PaymentProviders at rest (Secrets:MasterKey)

  /Freestore.Payment/               # Payment providers (separate project)
    IPaymentProvider.cs         # Provider contract + resolver (gateway-agnostic core)
    PaymentModels.cs, PaymentProviderResolver.cs, PaymentProviderExtensions.cs
    /Providers/NetsEasy/        # Nets Easy provider (first implementation, self-registering)

  /Freestore.Api/                   # Web API project
    /Controllers/               # 17 API controllers
      ProductsController.cs, CategoriesController.cs, CartController.cs,
      OrdersController.cs, AdminOrdersController.cs, OrderStatusController.cs,
      TenantsController.cs, MarketsController.cs, ApiKeysController.cs,
      AuthController.cs, FilesController.cs, CountriesController.cs,
      CurrenciesController.cs, DiscountsController.cs, PaymentsController.cs,
      TenantApiKeysController.cs, LogsController.cs
    /DTOs/                      # Data Transfer Objects
      /Requests/                # Request DTOs by domain
        /Auth/, /Products/, /Orders/, /Cart/, /Tenants/, /Markets/,
        /ApiKeys/, /OrderStatuses/
      /Responses/               # Response DTOs by domain
        /Products/, /Categories/, /Tenants/, /Markets/, /ApiKeys/, /Files/
    /Authentication/            # API Key auth handler; TenantAccess (tenant rule over claims);
                                # TenantScopedExtensions (OnlyIfAccessibleBy: look up, then check tenant); AppClaims (claim names)
    /Logging/                   # In-memory log buffer + provider behind GET /admin/logs
    /RateLimiting/              # Request limits (F11): options, limiter + policies, client address and scheme (trusted-proxy X-Forwarded-For / -Proto)
    /uploads/                   # Uploaded product images (tenant/market scoped)
    Program.cs                  # API configuration
    appsettings.json           # Configuration
```

## 17 Controllers

### 1. ProductsController
```csharp
GET    /api/v1/products                        // List products (market-scoped); +paged=true&page&pageSize returns {items,total,page,pageSize}
                                               // sort=newest orders by CreatedAt desc (the backoffice list); default is by name
                                               // no status = active only; status=all = every status a store manages
                                               // (soft-deleted excluded — pass status=deleted to see those)
POST   /api/v1/products                        // Create product
GET    /api/v1/products/{id}?status=           // Get current version (an API key sees active only unless status=all|<status>)
GET    /api/v1/products/by-slug/{slug}?marketId= // Get by URL slug (store-scoped, optional categoryId); see Product slugs
PUT    /api/v1/products/{id}                   // Update (creates new version)
DELETE /api/v1/products/{id}                   // Soft-delete (marks status "deleted")
DELETE /api/v1/products/{id}/permanent         // Hard-delete (removes all versions; cannot be undone)
GET    /api/v1/products/{id}/versions          // Get version history
GET    /api/v1/products/{id}/versions/{ver}    // Get specific version
POST   /api/v1/products/{id}/versions/{ver}/restore // Restore version
PATCH  /api/v1/products/{id}/stock             // Set stock (no new version)
```
**Stock can't go negative**: `[Range(0, int.MaxValue)]` on `Product.StockQuantity`,
`ProductVariant.StockQuantity` and `UpdateStockRequest`, so every write path (POST/PUT body, its
variants, and the stock PATCH) answers **400** rather than storing it — a client-side rule only
covers the client that has it. Order fulfilment still clamps at 0 as before.

**Tenant-scoped.** A product (any version: history, restore and purge included) of another tenant
answers **404** like a missing one. The list is pinned to the caller's tenant, so leaving `X-Tenant-ID` /
`tenantId` off no longer lists everyone, and naming another tenant is **403**. A create naming another
tenant, or a store of one, is **403**; an update keeps the stored tenant and store. Superadmin spans tenants.

**Status on single reads (F07).** `GET /products/{id}` and `GET /products/by-slug/{slug}` take the list's `status`
(`all`, or one status). Left out, an **API key** sees **active** products only and a **backoffice login** sees every status, as
before: a key is what a storefront holds, and a draft, inactive or deleted product must not render on a public page just because
someone typed its id. A product that fails the filter is the same **404** as a missing one. The Umbraco backoffice also holds a
key but edits drafts, so it asks `status=all`; that is a default, not a boundary (the list lets any key ask for `status=all`
too, so a key can still read drafts on purpose). Covered by `ProductStatusVisibilityTests`.

**What can be bought (F07).** The cart and checkout are anonymous (a shopper needs no account), so what keeps a draft out of a
cart is the product, not the caller: only an **active** product is sold. `POST cart/items` and `PUT cart/items/{id}` answer a
draft, inactive or deleted product like a missing one (**404** `Product not found`), and `POST orders` / `PUT orders/{id}` answer a
cart holding a product taken off sale after it was added (or one that no longer exists) with a **400** naming the lines to
remove, because a cart line is a snapshot that would otherwise still check out. Covered by `SellableProductTests`. **Not covered:**
an order already created is not re-checked when it is paid, and a variant's own `Status` is not looked at.

**Product slugs (F08).** `Product.Slug` is a lowercase `a-z0-9-` name for the product in a URL, unique among the *live*
products of one store (tenant + market) and shared by every version (a slug names the product, not a version). A create
without one derives it from the name (`blue-mug`, then `blue-mug-2`...); a given one is normalized and a taken or empty one is
a **400** `{ "message": … }`. An update without one keeps the current slug; a delete frees it (and a deleted product is not
found by slug). **Restoring** a version keeps the *current* slug, so it can't bring back one another product has taken since.
`GET /products/by-slug/{slug}` needs `marketId` (query or `X-Market-ID`; **400** without), uses the usual tenant rule, and
answers the same **404** for a missing slug, another tenant's product and a slug that lives in another store; `categoryId` also
requires the product to be in that category or below. The column is added by `SchemaUpgrader.EnsureProductSlugColumn` and
existing rows (and the demo products) get theirs from `ProductSlugs.Backfill` at startup, which is repeatable. The index is not
UNIQUE (uniqueness is among live products, and a restore flips two rows at once), so the rule is enforced in the API.
Covered by `ProductSlugTests`.

**Author of a version.** The name a version records (`versionCreatedBy`, and the "Restored by …" note on a
restore) is decided by `Authentication/ActingUser`, not by the client. A **login** is named by its own email
claim (else its account id); its `X-User-ID` header and a create body's `versionCreatedBy` are ignored. An
**API key** is a trusted integration (the Umbraco plugin names the backoffice user it acts for), so the name it
asserts is kept: `X-User-ID`, else a create body's `versionCreatedBy`, else `system`. Names are trimmed and
capped at 256 characters. The React admin still sends `X-User-ID` (the Files endpoints require it to be present),
but for a login it no longer has any effect. Covered by `ProductAuthorTests` and `ActingUserTests`.

### 2. CategoriesController
```csharp
GET    /api/v1/categories              // List categories (market-scoped)
POST   /api/v1/categories              // Create category
GET    /api/v1/categories/{id}         // Get category
PUT    /api/v1/categories/{id}         // Update category
DELETE /api/v1/categories/{id}         // Delete category
```
**Tenant-scoped** exactly like products: another tenant's category is **404**, the list is pinned to the
caller's tenant (another tenant's `tenantId` is **403**), a create into another tenant or store is **403**.

### 3. CartController / CartsController
```csharp
// Storefront (anonymous; X-Session-ID identifies the cart)
GET    /api/v1/cart                    // Get (or implicitly create) the session's cart
POST   /api/v1/cart/items              // Add item to cart
PUT    /api/v1/cart/items/{id}         // Update item quantity
DELETE /api/v1/cart/items/{id}         // Remove item
DELETE /api/v1/cart                    // Clear the whole cart

// Backoffice (authenticated: JWT or API key)
GET    /api/v1/carts?search&page&pageSize // Paged cart list for the market, UpdatedAt DESC
```
**Carts are persisted** in a `Carts` table (JSON `Items` column), keyed by `SessionId` — not held in
memory, and not mirrored as "new"-status orders. A cart has no customer info; that arrives with
`CreateOrderRequest` at checkout. `search` therefore matches session id and product names.

### 4. OrdersController
```csharp
GET    /api/v1/orders                  // List the caller's tenant's orders, paged (auth required). Filters:
                                       // status, paymentStatus, search + the advanced filter
                                       // (firstName/lastName/email/orderNumber/placedAfter/
                                       // placedBefore/properties/skus), all applied before paging
GET    /api/v1/orders/stats            // Analytics figures over every order of the store, scoped like the list:
                                       // counts per status, pending (pending/processing/new), revenue and
                                       // average from completed orders only (Services/OrderStatistics)
POST   /api/v1/orders                  // Create order from the session's cart (anonymous — see below)
GET    /api/v1/orders/{id}             // Get order details (auth required, tenant-scoped)
PUT    /api/v1/orders/{id}             // Update in place: rebuild an unpaid order from the session's
                                       // current cart, keeping Id/OrderNumber/CreatedAt (auth required, tenant-scoped)
PUT    /api/v1/orders/{id}/status      // Update status via OrderStatusService (auth required, tenant-scoped)
```
**Who may call what.** Every order route except `POST /orders` requires authentication (JWT or
`X-API-Key`) and is **tenant-scoped** by `Authentication/TenantAccess`: another tenant's order answers
**404**, exactly like a missing one, so ids can't be probed; the list is pinned to the caller's own
tenant (asking for another tenant's `X-Tenant-ID` is **403**); a superadmin is unrestricted; a caller
bound to no tenant sees nothing. The same goes for `POST /orders/{id}/payment`. `POST /orders` stays
anonymous (storefront checkout), so **there the caller chooses the tenant** — closing that needs
authenticated storefront keys (F04 / D03). `Order.PaymentWebhookSecret` is `[JsonIgnore]`d, so no
order endpoint — storefront or admin — ever serialises it. The claim names (`AppClaims`) and role
names (`Freestore.Data/Common/UserRoles`) are constants shared by the code that issues them and the code
that checks them.

The advanced filter's fields and matching rules live together in
`DTOs/Requests/Orders/OrderFilterRequest.cs` (`Apply(IEnumerable<Order>)`), so `AdminOrdersController`
can adopt them without a second copy — see [ctx-orders](../.claude/commands/ctx-orders.md) for the
per-parameter semantics. Every property declares `[FromQuery(Name = …)]`, so binding never depends on
the action's parameter name as a prefix.

`PUT /api/v1/orders/{id}` takes the same `CreateOrderRequest` body as POST and shares
`ApplyCartAndPricing` with it, so a re-submitted checkout re-prices exactly like a first submit. It returns **409** unless the order is still unpaid (`OrderStatusService.IsUpdatable`: not paid, shipped,
cancelled or refunded, and no `Authorized`/`Captured` payment) so a real sale can never be rewritten, and moves no stock.
It exists for storefronts that create the order before the payment step and would otherwise mint a
second order when the customer backs out and re-submits.

**Status lifecycle (D05).** `PUT /orders/{id}/status`, `PUT /admin/orders/{id}/status`, the payment webhook and
the `reassignTo` of an order-status delete all go through `OrderStatusService.CheckTransition`: payment only moves
forward (unpaid → paid/processing → shipped/completed), `cancelled` and `refunded` are final, a paid order never
returns to an unpaid status, an unpaid one can't be shipped or refunded, a shipped/completed one can't be cancelled.
A refusal is **409** (the webhook just records the payment and logs a warning); a status the store's own list lacks is
**400** (`CheckKnownToStore`; `paid`, `pending` and the after-payment status are exempt). Stock follows the phase,
not the literal `paid`. Full rule table: [ctx-orders](../.claude/commands/ctx-orders.md). Covered by `OrderLifecycleTests`.

### 5. AdminOrdersController
```csharp
GET    /api/v1/admin/orders            // List orders (admin; a tenant admin sees only their own tenant)
GET    /api/v1/admin/orders/{id}       // Get order details
PUT    /api/v1/admin/orders/{id}/status // Update order status
POST   /api/v1/admin/orders            // Import a historical order verbatim (migration)
PUT    /api/v1/admin/orders/{id}       // Upsert an order by id (migration)
```
`AdminOnly` means "a signed-in backoffice user", so these routes apply the same `TenantAccess` rules
as the storefront ones: a tenant admin stays inside their own tenant, only a superadmin spans tenants.
Import/upsert refuse a body naming another tenant (**403**), and the upsert — which deletes whatever
holds the id before re-adding it — answers **404** if that id is another tenant's order.

### 6. TenantsController
```csharp
GET    /api/v1/tenants                 // List all tenants
POST   /api/v1/tenants                 // Create tenant
GET    /api/v1/tenants/{id}            // Get tenant
PUT    /api/v1/tenants/{id}            // Update tenant
DELETE /api/v1/tenants/{id}            // Delete tenant
```
`AdminOnly` is any backoffice login, so the controller also applies the tenant rule: another tenant's id is
**404**, the list shows only the caller's own tenant, and a login bound to no tenant is refused. **Creating**
a tenant is the superadmin's alone (**403** otherwise): a new tenant belongs to nobody yet, so there is
nothing to compare the caller against.

### 7. MarketsController
```csharp
GET    /api/v1/markets?tenantId={id}   // List markets for tenant
POST   /api/v1/markets                 // Create market
GET    /api/v1/markets/{id}            // Get market
PUT    /api/v1/markets/{id}            // Update market
DELETE /api/v1/markets/{id}            // Delete market
GET/PUT   /api/v1/markets/{id}/shipping-methods       // Market's delivery options
GET/PUT   /api/v1/markets/{id}/leasing-periods        // Market's rental duration presets
GET/POST/PUT/DELETE /api/v1/markets/{id}/attributes       // Market's product-attribute library (variant axes; + bulk PUT)
GET/POST/PUT/DELETE /api/v1/markets/{id}/attribute-presets // Named bundles of attributes (+ bulk PUT)
GET/PUT   /api/v1/markets/{id}/tax-classes                    // Market's named tax rates (+ per-country overrides) + the flat fallback taxRate
GET/PUT   /api/v1/markets/{id}/currencies                     // Market's currencies (name, ISO 4217 code, formatting culture, format template, available-in countries)
GET/PUT   /api/v1/markets/{id}/countries                      // Market's countries + their checkout defaults (currency, shipping method, payment provider)
GET/PUT/DELETE /api/v1/markets/{id}/payment-providers[/{alias}]     // Market's payment providers (secrets masked) + active alias
GET       /api/v1/markets/{id}/payment-providers/{alias}/secrets/{key} // One Secret field, unmasked (404 unless declared Secret)
PUT/DELETE /api/v1/markets/{id}/payment-providers/{alias}/surcharge // Provider's surcharge fee for this market
```
Served under `/api/v1/admin/markets`. **Tenant-scoped**: every action resolves the market through
`OnlyIfAccessibleBy`, so another tenant's market answers **404** exactly like a missing one; the list is pinned
to the caller's tenant (another tenant's `tenantId` is **403**), and creating a market for another tenant is
**403**. Superadmin spans tenants. The seven settings reads (templates, shipping, leasing, tax classes,
currencies, countries, attribute presets) used to be `[AllowAnonymous]`; they are `AdminOrApiKey` now (F09), so
no credentials is **401**. They take a key, not just a JWT, because the Umbraco plugin reads them with its API key.

### 8. ApiKeysController
```csharp
GET    /api/v1/markets/{marketId}/api-keys           // List keys for the market
POST   /api/v1/markets/{marketId}/api-keys           // Generate new key (shown once)
DELETE /api/v1/markets/{marketId}/api-keys/{keyId}   // Revoke key
```
A key carries its market's tenant, so minting one for a market is acting as that tenant: the market must belong
to the caller's tenant (another tenant's market answers **404**), otherwise a login of one tenant could mint a
key for another and use it everywhere the tenant check applies.

**How a key is checked.** Keys are stored as a SHA-256 hash (`DataStore.HashApiKey`), never as the key.
`Authentication/ApiKeyAuthenticationHandler` hashes the presented `X-API-Key` and does **one indexed lookup**
(`WHERE KeyHash = @hash AND Status = 'active'` and not expired), then compares the two hashes with
`CryptographicOperations.FixedTimeEquals`. A generated key carries 256 random bits, so a fast unsalted hash is
the right storage (a salt would only stop the database from looking it up). A revoked key, or one whose
`ExpiresAt` has passed, is a 401. `LastUsedAt` is refreshed at most every 5 minutes, as a targeted update that
never fails the request, so treat it as approximate.

The old seed format `hash_of_<key>` (the raw key under a misleading name) is **no longer accepted**.
`DatabaseSeeder.MigrateLegacyApiKeyHashes` rewrites such rows in place at startup and logs how many: lossless
(the key is in the old value), repeatable, and rollback-safe (older builds accept the SHA-256 form too).
`SchemaUpgrader.EnsureApiKeyHashIndex` makes sure an existing database has the lookup index. Covered by
`ApiKeyAuthenticationTests` and `ApiKeyMigrationTests`. The demo data's keys are public: see [Seeding](#seeding).

### 9. FilesController
```csharp
POST   /api/v1/files/upload                                    // Upload product images (multipart/form-data)
GET    /api/v1/files/resize/{tenant}/{market}/{file}?width={w}&height={h} // Get resized image (cached 7 days)
DELETE /api/v1/files/{filename}                                // Delete uploaded image
```
**Features**:
- Uses SixLabors.ImageSharp for high-quality resizing
- Maintains aspect ratio with ResizeMode.Max
- Automatic browser caching (7 days via Cache-Control headers)
- Stores files at `/uploads/{tenantId}/{marketId}/`
- Supports: jpg, jpeg, png, gif, webp (max 5MB per file)

**Who may call what.** Upload and delete need a login or API key (the `X-User-ID` header is still required
but proves nothing). The tenant in `X-Tenant-ID` must be the caller's and the market in `X-Market-ID` a real
store of that tenant — **403** otherwise — and tenant, market and file name must each be a plain name:
they are joined into `uploads/{tenant}/{market}/{file}`, so a `../` in any of them (a header was enough)
used to walk out of the folder. `resize` stays **anonymous** (storefronts render product images from it) and
applies the same plain-name rule, so it only ever serves a file directly inside a store's folder.

**What resize decodes.** The upload checks only the extension, and ImageSharp picks a decoder from the file's
content, so `resize` decodes with `FilesController.ResizeDecoderOptions`: JPEG, PNG, GIF and WebP only, metadata
skipped. Anything else (a TIFF or BMP under any name, or a broken file) is **415** `Unsupported image format`, and
resized copies carry no EXIF/ICC. **ImageSharp is pinned at 3.1.12**: 3.2+ fails a Release build without a Six Labors
license key, and the 3.1.12 advisories (TIFF decoder, ICC profile parsing; encoder and HistogramEqualization ones
are code the API never calls) are out of reach with those options. Don't bump it, or remove the options, without
revisiting both. Covered by `ImageResizeTests`.

### 10. CountriesController
```csharp
GET    /api/v1/countries                // The full ISO 3166 reference list
GET    /api/v1/countries?marketId={id} // Exactly the countries that market sells to — empty if it has none configured
```
Asking for a market asks *where that market sells*, so a market with no countries answers an empty
list rather than standing in for the whole world. Callers that want the reference list — the country
presets in `Freestore → Options → Countries`, and the tax-rate override picker, since a tax law is
independent of where a store ships — omit `marketId`. `MarketSettings.ShippingZones` used to feed this
filter but was seeded with US *state* codes, so it matched no ISO country; it has been removed.

### 10b. CurrenciesController
```csharp
GET    /api/v1/currencies/presets      // { currencies: [{code,name,defaultCulture}], cultures: [{name,displayName}] }
```
Reference data for the currency editor, generated once from `CultureInfo.GetCultures` + `RegionInfo`
rather than a hardcoded table.

### 11. DiscountsController
```csharp
GET/POST         /api/v1/discounts       // List/create discounts (tenant+market scoped)
GET/PUT/DELETE   /api/v1/discounts/{id}  // Manage a discount
```
Needs a login or API key. Another tenant's discount is **404**; `X-Tenant-ID` naming another tenant (or a
store of one on a create) is **403**; no header means the caller's own tenant. An update keeps the stored
tenant and store whatever the body says. (The controller used to ask DI for a `DataStore`, which is never
registered, so every request was a 500; it now uses `DataStore.Instance` like the others.)

### 12. PaymentsController
```csharp
POST   /api/v1/orders/{id}/payment          // Create a payment via the market's provider, returns redirect URL
POST   /api/v1/payments/webhook/{provider?} // Provider payment status webhook (default/sole provider when omitted)
```

### 13. TenantApiKeysController
```csharp
GET/POST/DELETE  /api/v1/admin/tenants/{tenantId}/api-keys // Tenant-level API keys (not market-scoped)
```
Tenant-scoped like the market keys: another tenant's id answers **404**; only a superadmin can act across tenants.

### 14. LogsController
```csharp
GET /api/v1/admin/logs?level&category&search&after&take // Read back what the API logged (superadmin login only)
```

## Seeding

`DatabaseSeeder.SeedDatabase(context, SeedOptions)` runs on every startup (from `Program.cs`). What it may
create is decided by the host, never by the database it finds, and there is no default: the caller passes
`SeedOptions` (resolved by `Seeding/SeedSettings`).

| Setting | Default | Effect |
|---|---|---|
| `Seed:DemoData` | on in Development, off elsewhere | A database with no tenants gets the sample tenants, stores, catalog, orders and the `password123` demo users. Off: it stays empty and the first administrator is the configured one (`Admin:Email` / `Admin:Password`). |
| `Seed:DemoApiKeys` | on in Development, off elsewhere | The nine keys in `PublicSeedKeys` are created with the demo data. They are **public**: written in this repository and in the sample storefronts' settings. Off: **every start revokes any of them found in the database** (`RevokePublicSeedKeys`, logged as a warning). |

"Development" is `ASPNETCORE_ENVIRONMENT`: `launchSettings.json` sets it for `dotnet run`, the Dockerfile sets
Production, and ASP.NET treats an unset one as Production — so `dotnet run --no-launch-profile` gets an empty
database (set `ASPNETCORE_ENVIRONMENT=Development`). The test host (`ApiFactory`) runs as Development.

- **An existing database** is never reseeded or cleaned of demo data. Only the keys are revoked, which is what
  closes a database that was seeded before this gate existed, or in Development and deployed since. Revoked, not
  deleted (`RevokedBy = "system (public seed key)"`); a key someone minted in the admin is never touched.
- **Something still uses the keys (compatibility).** Set `Seed__DemoApiKeys=true` (an environment variable, e.g. in
  `deployment/docker-compose.yml`) and restart: nothing is revoked, and the keys an earlier start revoked are
  **restored** (`RestorePublicSeedKeys`), so it works even after the sweep has already run. Only what the sweep
  revoked comes back: a key closed by a person, or shipped revoked by the demo data, stays closed. Removing the flag
  closes them again at the next start. The startup log names every key revoked or restored (id and name). This keeps
  all nine public keys active, so prefer moving the consumer to a key made in the admin.
- **A public demo site** sets `Seed__DemoData=true` and gets the catalog without the keys; the keys need their own
  `Seed__DemoApiKeys=true`. Either one outside Development logs a startup warning.
- **Adding a demo key** means adding it to `PublicSeedKeys.All`: the seeder creates exactly that list and the sweep
  revokes exactly that list, and a test checks they agree.
- Covered by `SeedingTests` (seeder, sweep, settings) and, over real Production hosts, `PublicKeysInAnExistingDatabaseTests`,
  `NewProductionDatabaseTests` and `DemoDataInProductionTests`.

## Admin credentials

A deployment supplies its own admin account through configuration; without one the API keeps the
seeded `password123` demo users, which is the local-development path and nothing else (and outside
Development there are none unless `Seed:DemoData` is set, so a new deployment without these has no
user and logs a warning saying so).

```jsonc
"Admin": {
  "Email": "",      // Admin__Email  in a deployed environment
  "Password": ""    // Admin__Password
}
```

`DatabaseSeeder.ApplyConfiguredAdmin` runs on every startup (from `Program.cs`, right after seeding)
and is the whole mechanism:

- **Both values set** → the account is upserted as a `SUPERADMIN` (matched on email,
  case-insensitively, created as `admin-configured` if absent) and **every other user is
  deactivated**. `AuthController` already filters on `IsActive`, so the demo logins simply stop
  working — no change to the login path. The password is re-hashed on each boot, so rotating the
  secret takes effect on the next redeploy rather than needing a DB edit.
- **Either value blank** → nothing is deactivated, and any seeded user (`CreatedBy == "system"`) that
  a previous run switched off is switched back on, so dropping the config genuinely restores local
  behaviour. A previously configured admin keeps working: absent config can also mean a secret store
  (an optional Kubernetes secret, a missing `.env`) went missing, and revoking the only real account on
  that reading would lock an operator out of a live site. Startup logs a warning in this case.

The migration is in place — no reseed, no reset of `freestore.db`, matching the rest of the seeder.

`GET /api/v1/auth/config` (anonymous) exposes `{ demoLogin }` — false once credentials are
configured — so the admin UI knows not to pre-fill demo credentials. It returns only the flag, never
the configured email. Covered by `Freestore.Api.Tests/ConfiguredAdminTests.cs`.

With `deployment/docker-compose.yml` they come from `.env` (`FREESTORE_ADMIN_EMAIL` / `FREESTORE_ADMIN_PASSWORD`),
see [docs/SELF-HOSTING.md](../docs/SELF-HOSTING.md).

## JWT signing key

`Jwt:SecretKey` signs the login tokens, and `appsettings.json` ships a development value that is written in this
repository. `Authentication/JwtSecretCheck` (called from `Program.cs` before the JWT setup) refuses to start any host
that is **not Development** when the key is missing, is that shipped value, or is shorter than 32 characters; the error
names `Jwt:SecretKey` and the `Jwt__SecretKey` environment variable. Development is exempt so `dotnet run` needs no setup,
which is also why a host reachable by others must not run as Development.
`ApiFactory` sets its own test key because several test hosts run as Production. Covered by `JwtSecretCheckTests`
(including a test that the shipped value equals the one the check rejects, and a real Production host that does not start).

## Reading the API's logs remotely

`GET /api/v1/admin/logs` serves an in-memory ring buffer of recent log lines (`Freestore.Api/Logging/`),
so an integration can be debugged where there's no console to watch — a deployed container, or a
payment gateway. Needs a **superadmin login** (`SuperAdminOnly`): an API key is **401**, a login of one
tenant **403**.

- Response: `{ lastSequence, capacity, count, entries[] }`, entries oldest-first with
  `{ sequence, timestamp, level, category, message, exception }`
- Filters: `level` (minimum), `category` / `search` (case-insensitive substrings), `take` (default 200)
- Tail it by passing the previous response's `lastSequence` back as `after`
- **Not persisted, not tenant-scoped**: a restart empties the buffer, and the lines are those of every
  tenant, which is why only a superadmin may read them.
- **Never log a secret or a shopper's details**, here or anywhere: the same lines reach the console. The logged
  Nets request has its webhook token and `checkout.consumer` values masked (`***`), with the field names left in,
  because that token is all it takes to send a "paid" webhook. Covered by `LogExposureTests`.

What reaches the buffer is configured independently of the console, under the provider's `Memory`
alias — that's how the payment providers' Debug-level request bodies get captured without also
filling the container log:

```jsonc
"Logging": {
  "Memory": {
    "Capacity": 1000,                    // ring size, oldest line dropped when full
    "LogLevel": { "Default": "Information", "Freestore.Payment": "Debug" }
  }
}
```

With **no `Logging:Memory:LogLevel` section at all** the buffer captures **Debug and above** for
everything — the useful default for a diagnostics buffer, but note a provider-specific rule outranks
the general `Microsoft.*` dampers, so configure levels (as `appsettings.json` does) if framework
chatter starts crowding out what you're looking for.

## Rate limiting

On by default (F11), built on ASP.NET Core's own limiter (`Microsoft.AspNetCore.RateLimiting`, fixed windows, kept in memory — so counted per instance). Over the limit → `429 { "error": "Too many requests. Try again later." }` with `Retry-After`. Code is in `/RateLimiting/`; `UseApiRateLimiting()` sits **after** authentication/authorization and the static files, so a caller that proved who it is counts as that caller, and `/uploads` is not limited.

| Setting (`RateLimiting:*`, each `PermitLimit` per `WindowSeconds`) | Default | Counted per | Applies to |
|---|---|---|---|
| `Login` | 10 / 60 s | client address | `POST auth/login` (the attempt that would succeed too) |
| `Webhook` | 300 / 60 s | client address | `POST payments/webhook` — a gateway retries a `429`, so this only has to stop floods |
| `Storefront` | 600 / 60 s | client address | the anonymous `cart/*` endpoints and `POST orders` |
| `Images` | 600 / 60 s | client address | `GET files/resize/…` |
| `Anonymous` | 1200 / 60 s | client address | every request with no credentials (on top of the above) |
| `Authenticated` | 3000 / 60 s | API key, or signed-in user | every authenticated request |

`RateLimiting:Enabled=false` switches it off (a warning is logged at startup). A value below 1 stops the startup, naming the setting. The numbers are a generous ceiling, not a quota: a storefront calls the API from its own server, so many shoppers share one address — raise `Storefront` / `Anonymous` for a busy shop rather than letting real traffic reach them.

**Client address.** A limit "per address" is only meaningful if the address is the client's. Behind a reverse proxy the connection's address is the proxy's, so the real one is read from `X-Forwarded-For` — but only when the request came from a proxy we trust, since a caller can write that header itself and would otherwise get a fresh allowance on every request. `ClientIp:TrustPrivateNetworks` (default `true`: 10/8, 172.16/12, 192.168/16, loopback, fc00::/7 — where a pod-network ingress or a sidecar proxy sits) plus `ClientIp:KnownProxies` / `ClientIp:KnownNetworks` (CIDR) for a proxy on a public address. With nothing trusted the header is ignored (not "everyone trusted": the framework reads empty lists that way, so no trusted proxy means no forwarding middleware at all). Only the entry the nearest trusted proxy appended is used. IPv6 callers are counted per `/64`. If the proxy is a **public** address and is not listed, every client shares the proxy's bucket — the symptom is `429`s for unrelated users; list the proxy.

**Scheme.** `X-Forwarded-Proto` is believed from the same proxies (`UseTrustedProxyHeaders`, one pass for both headers) and sets `Request.Scheme`, which `files/upload` builds image URLs from. A public proxy that is not listed gives `http://` image URLs on an https site. `X-Forwarded-Host` is never read. Covered by `ForwardedProtoTests`.

**Not covered:** a request that fails authentication is answered `401` before the limiter and is not counted (cheap: a hash lookup / signature check on keys nobody can guess). Counters are per process, so with several replicas each counts separately. It is a floor against floods and guessing, not an account lockout. Tests run with the limiter off (`ApiFactory`); `RateLimitedApiFactory` turns it on with small limits.

## Payments (pluggable providers)

Payments live in their own **`Freestore.Payment`** project (a class library referenced by `Freestore.Api`) and go through a **provider abstraction** — `IPaymentProvider` + `PaymentProviderResolver` — so each market picks its gateway via `market.Settings.PaymentProvider`. `PaymentsController` is gateway-agnostic:
- `POST /api/v1/orders/{id}/payment` → resolves the market's provider, returns `{ paymentId, redirectUrl }` (`400` if no provider configured, `502` if the provider fails). Requires auth (JWT or `X-API-Key`).
- `POST /api/v1/payments/webhook/{provider?}` → the `{provider}` segment (or default/sole provider) verifies, parses and applies the body. Anonymous, but an **idempotent consumer**: events are deduplicated in `PaymentWebhookEvents`, `Order.PaymentStatus` only ever moves forward (`PaymentState` is ordered), and a failed `VerifyWebhookAsync` returns `401` instead of acking. That member's interface default **refuses**, so a new provider must implement it (or return `true` knowingly) before its webhooks settle anything (F10). On success it routes through `OrderStatusService` so stock is reserved.

**Provider secrets at rest (F06 / D07).** With `Secrets__MasterKey` set (32 random bytes, base64: `openssl rand -base64 32`), each provider's settings entry in `Markets.Settings` is stored as one AES-256-GCM string (`enc:v1:<keyId>:…`, bound to its alias), so a copy of the database, a backup or a PVC snapshot holds no usable gateway keys. The key is configuration, not data, so it works on any host: an env var, a Kubernetes secret, an Azure App Service setting or Key Vault reference. It is applied in the EF conversion of `Market.Settings` (`SecretProtection.StorageJson`), so controllers and providers see the same decrypted objects as before and **no API response changes** (masking, `secrets/{key}` and the raw Market responses of F47 behave as they did). Behaviour: no key → plain text as before, with a startup warning; first start with a key → `PaymentSecretsMigration` encrypts existing rows in place (repeatable, logged); a key that is set but invalid stops startup; rotation = new key in `Secrets__MasterKey`, old one in `Secrets__PreviousKeys__0`, the next start re-encrypts; an entry that cannot be decrypted (key removed or value edited) is logged once, read as "not configured" and written back untouched. Losing the key loses the stored gateway keys (the merchant re-enters them), so keep it apart from database backups. Not covered: `Orders.PaymentWebhookSecret`, which is still plain text. Tests: `PaymentSecretEncryptionTests`.

The generic layer (`Freestore.Payment/`) contains no gateway code. Providers self-register from their own folder (`Freestore.Payment/Providers/<Name>/`) via an `Add<Name>PaymentProvider()` extension; the API's `Program.cs` calls `AddPaymentProviders()` + `AddNetsEasyPaymentProvider()`.

**Every provider** also inherits six **common settings** — `continueUrl`, `cancelUrl`, `errorUrl`, `language`, `termsUrl`, `merchantTermsUrl` — declared once in `Freestore.Payment/PaymentCommonSettings.cs` and appended to every descriptor by `PaymentProviderDescriptor.Fields` (a provider declares only its own `ProviderFields`). They live in the same per-market settings bag, must be **absolute URLs**, and are validated by `PaymentCommonSettings.Validate()` before any gateway call — so `POST /orders/{id}/payment` takes **no body** and answers `400` (with the configured `errorUrl`) when Continue URL or Terms URL is missing or relative. Providers read them off `PaymentCreationContext.Common`.

**Nets Easy** is the first provider (`Freestore.Payment/Providers/NetsEasy/`): `NetsEasyClient` wraps the hosted-checkout REST API directly (no SDK); `NetsEasyPaymentProvider` reads a typed `NetsEasySettings` (live/test secret+checkout keys, `merchantNumber`, `testMode`, `merchantHandlesConsumerData` — every one of which is actually sent, except the checkout keys, which embedded checkout will need), maps the common Continue/Cancel/Terms/MerchantTerms URLs onto `checkout.returnUrl`/`cancelUrl`/`termsUrl`/`merchantTermsUrl` and the common `language` onto a `language` query parameter on the hosted-page URL Nets returns, sends tax **per line** as `taxRate`/`taxAmount` (rate from the active provider's tax class, `Order.Tax` allocated across the lines so `order.amount == sum(grossTotalAmount)`) rather than as a `"tax"` product line, prefills `checkout.consumer` from the order — a company (B2B) order (any order whose `CustomerInfo.CompanyName` is set) fills `consumer.company` and defaults the hosted page to B2B, otherwise `consumer.privatePerson`/B2C; both types are always offered so the shopper can switch — registers its webhook subscriptions per payment with a per-payment authorization token, and maps Nets' event names onto the shared `PaymentState`. On success the webhook advances `Order.Status` to the market's `OrderStatusAfterPayment` (default `paid`) — this requires the Nets webhook to reach the API, so set `Payments:PublicBaseUrl` (tunnel it locally).

**Full guide** (implementing/using providers, and a cross-gateway comparison of webhook shapes): [docs/PAYMENT-PROVIDERS.md](../docs/PAYMENT-PROVIDERS.md).

## Market-Level Commerce Settings

`Market.Settings` (`MarketSettings`) now also holds, managed via the `MarketsController` sub-resources above:
- `ShippingMethods`, `LeasingPeriods`
- `Currencies` (name + ISO 4217 code + formatting `Culture` + `FormatTemplate` + `CountryCodes`, where null/empty = all countries) and `Countries` (`MarketCountry`: name + ISO 3166 code + `DefaultCurrencyId`/`DefaultShippingMethodId`/`DefaultPaymentProviderAlias`). Managed in the Umbraco plugin under Freestore → store → Options → Currencies / Countries. `Market.Currency` remains the store's single **active** currency — these records add display/formatting metadata and the country list, they don't make pricing multi-currency
- `Attributes` (product-attribute library — variant axes with `{name, alias}` values) + `AttributePresets` (named bundles)
- `CustomPropertyTemplates` (each may carry an `AttributeId` to render its product value as a dropdown of the attribute's values)
- `DefaultLeasingFactor`, `CartOrderStatus`
- `PaymentProvider` (alias of the gateway for this market) + `OrderStatusAfterPayment` (order status set on a successful payment, regardless of provider) + `PaymentProviders` (generic per-provider settings bag, keyed by alias → opaque JSON each provider deserializes into its own typed model via `context.GetSettings<T>()`) — see [docs/PAYMENT-PROVIDERS.md](../docs/PAYMENT-PROVIDERS.md)
- `PaymentSurcharges` (optional flat fee per provider alias — `{ taxClassId, amount }` — applied when that provider is active) + `TaxClasses` (named tax rates with default + per-country override). The class named by the **active** provider's surcharge sets both the goods tax on carts/orders and that fee's own tax, via `MarketSettings.ResolveGoodsTaxRate()`; with no usable class it falls back to the flat `TaxRate` (editable on the Tax Classes screen in both admins) — see [docs/PAYMENT-PROVIDERS.md](../docs/PAYMENT-PROVIDERS.md) and [docs/TAX-CLASSES.md](../docs/TAX-CLASSES.md)

## Data Store

**SQLite Database** (`freestore.db`):
- Persistent storage across API restarts (including carts)
- **Never delete `freestore.db` to pick up a schema change** — `EnsureCreated()` is a no-op on an existing
  file, so additive changes go through `SchemaUpgrader` (called from `Program.cs` after
  `EnsureCreated()`): `ALTER TABLE ... ADD COLUMN` for columns, `CREATE TABLE IF NOT EXISTS` for new
  tables such as `Carts`. `CartSchemaUpgraderTests` asserts the hand-written SQL and the EF model
  agree, since drift would only surface at runtime on an upgraded database.
- Entity Framework Core with JSON column support
- Automatic database creation and seeding
- **Reset capability**: Delete `freestore.db` file, restart API → fresh database

**DataStore.cs** - Data access layer using EF Core:
```csharp
public class DataStore
{
    // Factory pattern for thread-safe DbContext access
    private DbContextOptions<FreestoreDbContext> _dbOptions;

    private FreestoreDbContext CreateContext()
    {
        return new FreestoreDbContext(_dbOptions);
    }

    // Each operation creates a new scoped context
    public List<Product> GetProducts()
    {
        using var context = CreateContext();
        return context.Products.AsNoTracking().ToList();
    }

    public void AddProduct(Product product)
    {
        using var context = CreateContext();
        context.Products.Add(product);
        context.SaveChanges();
    }
    // ... etc
}
```

**FreestoreDbContext.cs** - Entity Framework Core DbContext:
- Stores complex types as JSON (Lists, Dictionaries, nested objects)
- **Composite primary key for Products**: `{Id, Version}` to support versioning
- Uses `.AsNoTracking()` for read-only queries to avoid tracking conflicts
- Optimized indexes for common queries
- Supports product versioning with full history

## Seed Data

**SeedData.cs** provides:
- 3 Tenants (A, B, C)
- 7 Markets across tenants
- 12 Products (market-1 only)
- 5 Categories (hierarchical)
- 6 Orders (various statuses)
- 9 API Keys (various markets), stored as SHA-256 hashes like any minted key. The raw demo keys are still public in `DatabaseSeeder` (F02)
- 3 Mock users (for auth reference)

## Multi-Tenancy Headers

**Every request should include**:
```csharp
X-Tenant-ID: tenant-a
X-Market-ID: market-1
```

**API Key requests** (showcase):
```csharp
X-API-Key: sk_live_...
```

Controllers filter data based on these headers.

## Common Tasks

### Add New Endpoint
1. Add method to controller
2. Update DataStore if new entity
3. Add seed data if needed
4. Test with Swagger

### Add New Entity Field
1. Update entity class in `Freestore.Data/Entities/`
2. Update seed data in `Freestore.Data/DatabaseSeeder.cs`
3. Frontend will auto-pick up changes

### Change API Contract
1. Update controller method
2. Update model if needed
3. Inform frontend team
4. Document breaking changes

### Debug Data
1. Use Swagger UI: http://localhost:5180/swagger
2. Check SQLite database: `freestore.db` (use DB Browser for SQLite)
3. Reset data: Delete `freestore.db` and restart API

## CORS Configuration

Allowed origins come from `Cors:AllowedOrigins` (`Cors__AllowedOrigins__0`, `__1`… as environment variables):
- **Development** (`appsettings.Development.json`): http://localhost:5173 (admin frontend) and http://localhost:5025
  (showcase website)
- **Otherwise** (`appsettings.json`): https://127.0.0.1:5173; a deployment sets its own

Configuration arrays merge **by index**, so an environment file's entries replace the base file's from the first
one on. The localhost list in `Program.cs` only applies when no configuration defines any origins, which the shipped
`appsettings.json` always does.

## Product Versioning

**Every product update creates a new version**:
- Sequential version numbers (v1, v2, v3...)
- Full product snapshot stored in database
- **Uses composite primary key `{Id, Version}`** in Products table
- `IsCurrentVersion` flag marks the active version
- All versions persist in database for complete history
- Restore creates new version from historical snapshot

```csharp
// Update flow
PUT /api/v1/products/123
→ Marks existing product as IsCurrentVersion = false
→ Creates new Product row with incremented version number
→ Sets IsCurrentVersion = true on new version
→ Both versions coexist in database (composite key)
```

**Database Schema**:
```sql
-- Products table uses composite primary key to support versioning
PRIMARY KEY (Id, Version)
-- This allows multiple versions of same product (same Id, different Version)
-- Queries filter by IsCurrentVersion to get active version
```

## Important Notes

- **SQLite persistence** - Data persists across restarts
- **Easy reset** - Delete `freestore.db` file to start fresh
- **HTTP-level tests** - `Freestore.Api.Tests/ApiFactory` hosts the real pipeline (authentication,
  policies, routing, JSON) with `WebApplicationFactory` over a throwaway SQLite file — it refuses to
  seed anything that isn't that file, so `freestore.db` is never touched. Use it for anything about 401/403/404
  or what ends up in a response body; direct `new XController()` tests can't see those (give them a
  caller with `TestAuth.AsSuperAdmin()`). Tests that use it join the `DataStore` collection.
- **Auth is per endpoint** - There is no fallback policy: an action with neither `[Authorize]` nor
  `[AllowAnonymous]` is open, and on such an endpoint an `X-API-Key` isn't even evaluated. The
  `EndpointAuthCoverageTests` pin today's set of those endpoints (all on purpose now — cart, login,
  checkout), so a new one can't slip in unnoticed. Every controller that holds tenant data is
  tenant-scoped (above), except what is anonymous by design: the cart and `POST /orders`, where the caller
  still chooses the tenant (F04 / D03).
- **Tenant scoping pattern** - `TenantAccess` is only the rule over claims (`CanAccess`, `TryResolveTenant`).
  For a by-id endpoint look the entity up in the controller, then pass it through
  `OnlyIfAccessibleBy(User, e => e.TenantId)` and answer `NotFound()` on null: a foreign tenant's entity
  is deliberately the same answer as a missing one. A foreign tenant is **404 everywhere** (not 403); only a
  list asking for another tenant's `tenantId` is 403. Error bodies are unchanged — `NotFoundError("Market")`
  builds the `{ "error": "Market not found" }` 404 that the key and order-status controllers share.
  Controllers that take their scope in headers (OrderStatus, Discounts, Files) keep the headers as they were
  but answer **403** when `X-Tenant-ID` names a tenant that isn't the caller's, and **403** to a write that
  names a store of another tenant (`TryResolveTenant`, then a check of the store's own tenant).
- **References in a body** - a category's `ParentId` and a product's `CategoryIds` are checked by
  `Services/CatalogReferences` on create and update: each must name a category **of the same tenant and the same
  store**, and a parent may not make the category its own ancestor. Anything else is a **400** `{ "message": … }`,
  and a missing, foreign and other-store category get the same answer (`Parent category not found` /
  `Category not found: <id>`), so the reply shows nothing about ids that live elsewhere. Only references being
  *added* are checked: a row saved before this can hold a bad one the admin screens cannot show, so re-saving it
  keeps working (and the bad reference can be removed, not replaced by another). Loops matter beyond tidiness:
  `GET /products?categoryId=` walks the descendants, and that walk used to recurse until the process died
  (`Stack overflow`) when a category was its own ancestor, so it now visits each category once
  (`DataStore.GetCategoryWithDescendants`). **Restoring a product version** brings the old row's `CategoryIds` back
  with it, so they get the same rule: a category deleted since (the delete check looks at current versions only) or one
  that was never valid is left out, not restored, and the version's `ChangeNotes` say which; there is no body to fix,
  so refusing would strand the restore. Categories the current version already holds are kept. Covered by `CatalogReferenceTests`.
- **Rate limiting** - On by default; see [Rate limiting](#rate-limiting) below
- **SQLite for development** - Swap to SQLServer for production scale
- **Image storage** - Files stored locally at `/uploads/{tenantId}/{marketId}/`
- **Image caching** - Static files and resized images cached for 7 days
- **Image optimization** - SixLabors.ImageSharp package for on-the-fly resizing
- **`Microsoft.Bcl.Cryptography` is pinned** - `Freestore.Api` references 10.0.16 directly: the token packages bring 10.0.2, which NuGet audit flags. Drop the pin when they resolve a fixed version themselves

## Troubleshooting

**API not starting**: Check port 5180 is free

**CORS errors**: Verify origin in Program.cs CORS config

**Data reset**: Delete `freestore.db` file and restart API

**404 errors**: Check route in Swagger docs

**Database locked**: Close any SQLite database viewers before restarting API

**Product update errors**: If you see "UNIQUE constraint failed" errors, delete `freestore.db` and restart. The database will be recreated with the correct composite primary key schema.

**DbContext concurrency errors**: DataStore uses factory pattern with scoped contexts per operation. Each method creates its own `using var context = CreateContext()` instance to avoid threading issues.

## Scaling to Production

When ready for production scale:
1. **Migrate from SQLite to SQLServer** (EF Core makes this easy!)
2. Add real authentication (OAuth2/OIDC)
3. Add validation and error handling
4. Review the rate limits for your traffic ([Rate limiting](#rate-limiting)) and, behind a proxy, the `ClientIp` settings
5. Add logging and monitoring
6. Deploy it where you like: a Dockerfile and `deployment/docker-compose.yml` are included ([docs/SELF-HOSTING.md](../docs/SELF-HOSTING.md)); never as Development

---

**For API integration patterns, see**: [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md)
