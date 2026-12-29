# Sample Content Structure (sample-site)

Mirrors the **market-1** catalog (`tenant-a` / Downtown Store) as an Umbraco content tree, so the
plugin's routing, pickers and workspace view all have real data to sit on.

Built against Umbraco **17.8.2**. Source of truth is the Freestore API, not this file — if the seed
catalog changes, re-derive from `GET /api/v1/categories` + `GET /api/v1/products`.

> **The content is not in source control.** It lives in
> `sample-site/Ukad.Freestore.Demo/umbraco/Data/Umbraco.sqlite.db`, which is gitignored (`.gitignore:82`).
> The schema is not needed from there any more: on a fresh clone the package's migration creates the
> three document types and the picker data types on the first start (F19), and the controllers name
> their views, so no template records are needed either. What remains is the content tree below.

## Document types used

| Alias | Properties | Allowed children | At root |
|-------|-----------|------------------|---------|
| `storeRoot` | `storeId` (Store Picker) | `categoryPage` | yes |
| `categoryPage` | `categoryName` (TextBox), `categoryId` (Category Picker) | `categoryPage`, `productPage` | no |
| `productPage` | `productId` (Product Picker) | — | no |

The package creates them without `categoryName`, which nothing reads. The Store Picker element ships with the plugin
(`Freestore.PropertyEditorUi.StorePicker`) and lists markets from
`/umbraco/management/api/freestore/markets`.

## The store node

The **root node is the store selector**, not a category. It carries `storeId` (Store Picker), and
every descendant resolves its market by walking up to it — `CategoryPickerApiController
.GetValueWithAncestorFallback` does exactly this, and its own comment names the shop root as the
intended place to set it. That is what tells the system *which store a product came from* and
*which store an order is saved to*.

One Umbraco site can therefore serve several markets by giving each branch its own store node —
the global `Freestore.MarketId` key-value is a legacy fallback, not the model.

## Target tree

```
Downtown Store            [storeRoot]  storeId = market-1   ← site root, store selector
├── Electronics                    [cat-1]
│   ├── Small Electronics          [cat-1-1]
│   │   ├── Watches                [cat-1-1-1]
│   │   │   └── Smart Watch Pro                    → prod-2
│   │   └── Headphones             [cat-1-1-2]
│   │       └── Wireless Bluetooth Headphones      → prod-1
│   └── Computer Accessories       [cat-1-2]
│       └── 4K Webcam                              → prod-3
├── Clothing                       [cat-2]
│   ├── Classic Cotton T-Shirt                     → prod-4
│   ├── Denim Jeans - Slim Fit                     → prod-5
│   ├── Winter Jacket                              → prod-6
│   ├── Men's Clothing             [cat-2-1]
│   └── Women's Clothing           [cat-2-2]
├── Home & Garden                  [cat-3]
│   ├── LED Desk Lamp                              → prod-7
│   └── Garden Tool Set                            → prod-8
├── Sports & Outdoors              [cat-4]
│   ├── Yoga Mat Premium                           → prod-9
│   └── Camping Tent 4-Person                      → prod-10
└── Books                          [cat-5]
    ├── Programming Guide 2024                     → prod-11
    └── Cookbook Collection                        → prod-12
```

**1 store node + 11 category nodes + 12 product nodes.** The store node must stay the *only* root
node, otherwise Umbraco prefixes its name onto every URL and `/electronics/` becomes
`/downtown-store/electronics/`.

## Deliberately excluded

Two market-1 products get no node, because neither resolves to a category in this tree:

| Product | Reason |
|---------|--------|
| `prod-3d7198e1` "GoodVariants" | no `categoryId` set |
| `prod-6806a436` "Provider Photo Test Product" | `categoryId` is `cat-wb-f17204ea9f84`, which is not a market-1 category |

Both are still reachable through the Freestore section — they just have no content node.

## Pre-existing nodes

Four `categoryPage` nodes (Biltransportsläp, Tippvagnar, Skåpsläp, Personalvagnar) came from a
different dataset and pointed at `cat-wb-*` categories absent from market-1, so their category
listings were always empty. Moved to the Recycle Bin; recoverable from there.

## Steps

**Phase A — schema (new)**
- [x] A1. Create the Store Picker data type (`Freestore.PropertyEditorUi.StorePicker`)
- [x] A2. Create the `Store Root` template + `Views/StoreRoot.cshtml`
- [x] A3. Create the `storeRoot` document type — `storeId` property, allow at root, allows `categoryPage`
- [x] A4. Turn OFF allow-at-root on `categoryPage` so the store node is the only root

**Phase B — restructure content**
- [x] B1. Create the store node, set `storeId` = market-1 (Downtown Store), publish
- [x] B2. Move the 5 top-level categories under the store node
- [x] B3. Bin the old `Root` node (takes the 4 stale nodes with it)
- [x] B4. Verify `/electronics/`, `/clothing/`, `/books/` still resolve — the store node must be the only root

**Phase C — finish the catalog**
- [x] C1. 11 category nodes created and verified
- [~] C2. 12 product nodes — **6 of 12 done**, see table below

**Phase D — make the storefront honour the store**
- [x] D1. `Services/StoreContext.cs` — ancestor walk for `storeId`, remembered in an `freestore_store` cookie
- [x] D2. `CategoryPageController` passes the resolved market to the market-aware reads
- [x] D3. `StoreCartService` sends the remembered store as `X-Market-ID` (cart + order writes)

Verified end-to-end: the same product added with `freestore_store=market-1` creates a cart in market-1,
and with `freestore_store=market-2` creates one in **market-2** — the global setting is market-1, so the
store cookie is demonstrably what routes it.

### Follow-up: market scoping for by-id reads (not done)

`GetCategoryAsync` / `GetProductAsync` still resolve outside the store, and adding a `marketId`
parameter to them alone would achieve nothing, because the **API endpoints take no market either**:

```csharp
[HttpGet("{id}")] public ActionResult<Category> GetCategory(string id) => _store.GetCategory(id);
[HttpGet("{id}")] public ActionResult<Product>  GetProduct(string id)  => …FirstOrDefault(p => p.Id == id);
```

Compare the list endpoints beside them, which accept `marketId` *and* `X-Market-ID` and filter on
`c.MarketId == effectiveMarketId`. Making by-id reads store-scoped is a two-repo change:

1. `Freestore.Api` — accept and honour a market on both by-id endpoints
2. `CommerceApiClient` — add `string? marketId = null` (source-compatible; nothing implements
   `ICommerceApiClient` by hand; a site's tests can use `Substitute.For<>`)
3. **Cache keys must include the market.** They are `Freestore_Category_{id}` / `Freestore_Product_{id}`
   today. Adding market scoping without re-keying the cache would serve one store's category or
   product to another — a silent cross-store leak that only appears under multi-store, which is
   exactly what the feature is for. `CountriesCacheKey(marketId)` in the same file is the pattern.

Exposure while this is outstanding: ids are unique across markets in this data, so a by-id read
returns the right record — it just isn't *enforced* to the store.

Today the storefront ignores `storeId` entirely: `StoreCartService.CreateClientAsync` sends the
global `settings.MarketId`, so **every order lands in the globally-configured market** no matter
which store branch the shopper browsed. `CommerceApiClient` already takes an optional `marketId` on
every read method, so the plumbing exists — the storefront just never passes it.

### Remaining product nodes

| Product | Parent category | API id |
|---------|-----------------|--------|
| Garden Tool Set | Home & Garden | `prod-8` |
| LED Desk Lamp | Home & Garden | `prod-7` |
| Camping Tent 4-Person | Sports & Outdoors | `prod-10` |
| Yoga Mat Premium | Sports & Outdoors | `prod-9` |
| Cookbook Collection | Books | `prod-12` |
| Programming Guide 2024 | Books | `prod-11` |

## How to add a product node (the flow that works)

The Product Picker lists the products of the category set on the page's parent (or nearest ancestor).
On the create form the page does not exist on the server yet, so the picker reads the parent's key from
the create URL and asks `products-for-parent/{parentKey}` (F22); a saved page uses `products-for-node`.
One pass:

1. Create the node under the category and pick the product (the name fills in from it).
2. **Save and publish.**

If the picker shows *"Save and publish this page first"*, it could not find the parent (for example in a
Block List overlay): save once, then pick the product.

Deep-linking to `.../document/create/parent/document/{parentId}/{docTypeId}/invariant` on a cold
backoffice boot renders a blank screen; open `/umbraco/section/content` first, then navigate.

---

## Prices

The storefront shows prices in the currency of the store being shopped (`StorePriceFormatter`): the
store's active currency, formatted with that currency's culture and format template when the store
sets them in **Freestore → store → Options → Currencies** (for example `sv-SE` and `{0:n0} kr`). Without
them, the page's culture formats the number and the currency supplies the symbol. The cart, checkout
and receipt use the store their cart or order belongs to. Read once per store and cached for five
minutes, so a change in the backoffice shows up after that.

## Payments

Checkout now attempts a **real payment** first: `CheckoutController.PlaceOrder` creates the order,
remembers it in an `freestore_pending_order` cookie, then calls `POST /api/v1/orders/{id}/payment` and
redirects the shopper to the provider's hosted page.

The API resolves the provider from **`order.MarketId`**, so payment automatically follows whichever
store the order was placed in — no market header needed on the payment call.

### Return routes

The provider's Continue/Cancel/Error URLs are static per-market settings and carry no order id, so
the pending-order cookie is what identifies the order on return.

| Setting | Point it at | Behaviour |
|---------|-------------|-----------|
| `continueUrl` | `{site}/checkout/complete` | Re-reads the order. Paid → confirmation. Not yet paid → **Processing** page |
| `cancelUrl` | `{site}/checkout/cancelled` | "Nothing charged", basket intact |
| `errorUrl` | `{site}/checkout/failed` | "Payment failed", try again |

`/checkout/complete` deliberately does **not** treat the shopper's return as proof of payment — the
webhook decides that. An order that hasn't been confirmed yet shows as processing rather than as a
completed sale.

The cart is emptied (`DELETE /cart`) on `/checkout/complete` and after a demo auto-pay. The API keeps a
cart after its order is created, so an unpaid order can be re-submitted from it; once the order is paid,
clearing it is the storefront's job. A cancelled payment leaves the cart as it was.

### `Checkout:DemoAutoPay`

```jsonc
"Checkout": { "DemoAutoPay": false }   // appsettings.json; true only in appsettings.Development.json
```

Only decides what happens when a real payment **can't be started**: `true` marks the order paid so
the demo still completes (no extra notice on the receipt, since the checkout page already declares
Demo Mode) and `false` shows the error.

It is **off by default and only honoured in the Development environment** (D04): outside Development a
`true` is ignored with a startup warning, so a deployed site with a broken provider can never produce
"paid" orders that were never paid. `appsettings.Development.json` switches it on so a local
`dotnet run` still completes the demo checkout.

The fallback always logs a warning naming the real reason, so a provider that *should* work but
doesn't is still diagnosable from the log:

```
[WRN] Falling back to demo auto-pay for order {id} - real payment could not start: {error}
```

Without the fallback, a payment that can't start is logged as an error instead
(`Payment could not be started for order {id}: {error}`), and the shopper sees the message.

**Set it to `false` in `appsettings.Development.json` once a provider is configured for real** — otherwise a
broken provider config on your machine silently produces "paid" orders that were never paid.

Note the failure mode is not just "no provider". Nets Easy is the only registered provider, so the
resolver picks it by default even on an unconfigured market, which then fails on its own settings:

```json
{"message":"Continue URL is required for this payment provider","errorUrl":""}
```

That is what an out-of-the-box checkout hits today, and what the fallback covers.

### Still needed for real payments

1. Provider credentials on **market-1** (Nets Easy test secret + checkout key, merchant number,
   `testMode`) plus the six common settings — all **absolute URLs**, validated before any gateway call
2. `Checkout:DemoAutoPay` → `false` (already the default; drop it from `appsettings.Development.json` locally)
3. A reachable webhook: `Payments:PublicBaseUrl` is set to an ngrok URL in `api/Freestore.Api/appsettings.json`,
   and that tunnel must actually be running against port 5180 — otherwise payments succeed at the
   gateway and the order sits unpaid forever
