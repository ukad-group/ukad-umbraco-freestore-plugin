# Self-hosting the Freestore API

The `Ukad.Freestore` package is a client: it needs a running instance of this API, and **you host that
instance yourself**. This guide takes you from nothing to a connected Umbraco site.

Time needed: about 15 minutes.

```
Umbraco site (the package) ──HTTP, X-API-Key──► Freestore API ──► SQLite file + uploads folder
```

The Umbraco **server** calls the API. Visitors' browsers never talk to it, so the API doesn't need to be public,
except for payment webhooks (see [Payments](#payments)).

## 1. Run the API

You need [Docker](https://docs.docker.com/get-docker/) with Compose. Clone the repository and start the API from
the `deployment` folder:

```bash
git clone https://github.com/ukad-group/ukad-umbraco-freestore-plugin.git
cd ukad-umbraco-freestore-plugin/deployment
cp .env.example .env
```

Edit `.env` and set all four values:

| Variable | What to put there |
|---|---|
| `FREESTORE_ADMIN_EMAIL` | Your administrator login. |
| `FREESTORE_ADMIN_PASSWORD` | A long, unique password. |
| `FREESTORE_JWT_SECRET` | A random string of at least 32 characters, for example the output of `openssl rand -base64 48`. **Never keep a value from this repository**: anyone who knows the secret can forge an administrator token. |
| `FREESTORE_MASTER_KEY` | The output of `openssl rand -base64 32`. It encrypts the payment gateway keys in the database. Keep a copy, but not next to the database backups: if you lose it, you enter the gateway keys again. |

Then build and start it:

```bash
docker compose up -d --build
```

The API listens on `http://localhost:5180`. Check it:

```bash
curl http://localhost:5180/api/v1/auth/config
# {"demoLogin":false}
```

`demoLogin:false` means your own administrator is active and the sample users are off. A new database starts
**empty**: no tenants, no products, no sample keys.

Data lives in two Docker volumes: `freestore-data` (the SQLite database) and `freestore-uploads` (uploaded images).

> **No Docker?** The API is a normal ASP.NET Core 10 app. Run `dotnet run --no-launch-profile` in `api/Freestore.Api`
> with `ASPNETCORE_ENVIRONMENT=Production`, `ASPNETCORE_URLS=http://localhost:5180` and the same settings as
> environment variables: `Admin__Email`, `Admin__Password`, `Jwt__SecretKey`, `Secrets__MasterKey` and
> `ConnectionStrings__DefaultConnection` (for example `Data Source=/var/lib/freestore/freestore.db`). Don't leave out
> `--no-launch-profile`: a plain `dotnet run` always starts as Development, with the demo data and its public keys.

## 2. Create your tenant, store and API key

An empty API has nothing the package can connect to yet. Create three things with `curl`. The commands below
use the address from step 1; change `API` if yours differs.

**Log in** with the administrator from `.env`:

```bash
API=http://localhost:5180/api/v1

curl -s -X POST $API/auth/login -H 'Content-Type: application/json' \
  -d '{"email":"you@example.com","password":"your-password"}'
```

Copy the value of `token` from the response:

```bash
TOKEN=<paste the token>
```

**Create the tenant.** This is your business. Its `id` is the **Tenant ID** you give the package.

```bash
curl -s -X POST $API/admin/tenants \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"id":"my-shop","name":"my-shop","displayName":"My Shop","contactEmail":"you@example.com"}'
```

**Create a store** (the API calls it a market). Products, categories and orders belong to a store. You can add
more later.

```bash
curl -s -X POST $API/admin/markets \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"id":"main","tenantId":"my-shop","name":"Main store","code":"main","currency":"EUR"}'
```

**Create an API key** for the Umbraco site. A tenant-level key works for every store of the tenant.

```bash
curl -s -X POST $API/admin/tenants/my-shop/api-keys \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"name":"Umbraco site"}'
```

The response contains the key in the `key` field. **It is shown once and the API stores only its hash.** Copy it
now. If you lose it, create another and revoke the old one.

Use one key per Umbraco environment (development, staging, production), so you can revoke one without
touching the others.

## 3. Connect Umbraco

Install the package (`dotnet add package Ukad.Freestore`), then in the backoffice open
**Settings → Freestore Settings** and fill in the Connection tab:

| Field | Value |
|---|---|
| API Base URL | `http://localhost:5180/api/v1` if the API runs on the same machine. If Umbraco runs in the same Compose project, use `http://freestore-api:8080/api/v1`. Always end with `/api/v1`. |
| Tenant ID | `my-shop` (the `id` from step 2). |
| API Key | The key from step 2. |

Click **Test Connection**. You should see a success message with your tenant's name and its stores. Then click
**Save**.

The rest of the package setup (document types, pickers, rendering) is in the
[package README](../umbraco/plugin/Ukad.Freestore/README.md).

## 4. Add your first category and product

A new store has no categories or products. You create them in Umbraco, with the **+** button next to the pickers.
The package has already added the three document types used here.

1. In **Content**, create a **Store Root** page, pick your store in the Store Picker, and click **Save and publish**.
2. Under it, create a **Category Page**, give it a name and **save it first**: until the page is saved, the picker
   doesn't know which store it belongs to. Then click **+** next to the Category Picker, enter the category's name
   and click **Create**. The new category is selected for you. Click **Save and publish**.
3. Under the category page, create a **Product Page**. Click **+** next to the Product Picker, choose **Solo product**,
   enter a name, SKU and price, and click **Create**. Click **Save and publish**.
4. Open the page's **eCommerce** tab to set the stock, description, images and variants.

The **+** button shows only while nothing is selected. Categories created this way are top-level; to nest one, or to
import a whole catalog, use the API (`POST /api/v1/categories`, `POST /api/v1/products`).

## 5. Before you go live

- **Use HTTPS** in front of the API (a reverse proxy such as Caddy, nginx or Traefik). The key travels in the
  `X-API-Key` header. Set the API Base URL in Umbraco to the `https://` address.
- **Behind a proxy**, the API must know which proxies to trust. Otherwise rate limiting sees the proxy's address for
  every visitor, and uploaded images get `http://` addresses, which browsers may block on an https page. The defaults
  trust private networks. For a proxy on a public address, set `ClientIp__KnownProxies__0` (or
  `ClientIp__KnownNetworks__0`) to its address. The proxy has to pass on `Host` and send `X-Forwarded-For` and
  `X-Forwarded-Proto`: Caddy and Traefik do that by default, nginx needs `proxy_set_header` lines.
- **Back up** the `freestore-data` and `freestore-uploads` volumes, and keep `FREESTORE_MASTER_KEY` somewhere else.
  The database is a single SQLite file (`/app/data/freestore.db` in the container). SQLite means **one API instance**:
  don't scale it to several replicas.
- **Don't enable the demo seed** (`Seed__DemoData`, `Seed__DemoApiKeys`) on a real site. The demo API keys are
  written in this repository, so anyone can use them. Without the flags, the API revokes them on every start.
- **Keep secrets out of git.** `.env` is for your machine or your deployment tool only.

### Payments

Payment providers confirm payments by calling a webhook on the API. For that, the API must be reachable from the
internet, and you set its public address:

```
Payments__PublicBaseUrl=https://api.example.com
```

Add it to the `environment` section of `deployment/docker-compose.yml`. Provider settings (for example Nets Easy
keys) are saved per store through the API; see [PAYMENT-PROVIDERS.md](PAYMENT-PROVIDERS.md).

### Updating

Pull the new code, then rebuild and restart:

```bash
git pull
cd deployment
docker compose up -d --build
```

The API upgrades its database at startup. Back up the `freestore-data` volume first.

If Compose stops with `Set FREESTORE_MASTER_KEY in .env`, your `.env` is from before that setting existed. Add it (see
step 1); the next start encrypts the gateway keys already in the database.

## Troubleshooting

| Symptom | What to check |
|---|---|
| Login returns `401` | Wrong `FREESTORE_ADMIN_EMAIL` or `FREESTORE_ADMIN_PASSWORD`. The password is re-applied on every start, so after changing `.env` run `docker compose up -d` again. |
| The log says no user is configured | `Admin__Email` or `Admin__Password` is empty. A new database has no users until both are set. |
| The API stops at startup with `Invalid secrets configuration` | `FREESTORE_MASTER_KEY` is not 32 bytes in base64. Use the output of `openssl rand -base64 32` as it is. |
| Test Connection shows `401` | The key is missing, revoked or mistyped. The demo keys from this repository never work on a production API. |
| Test Connection shows `404` | The Tenant ID doesn't exist, or the API Base URL doesn't end with `/api/v1`. |
| Test Connection can't connect | The Umbraco **server** can't reach the API. Test from that machine (`curl` the `auth/config` address), not from your browser. |
| Everything was fine, now all logins fail after a redeploy | `FREESTORE_JWT_SECRET` changed. Existing tokens stop working; log in again. |

To read the API's log: `docker compose logs -f freestore-api`.
