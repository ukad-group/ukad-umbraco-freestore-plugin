# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability in this project, please report it responsibly.

**Do NOT open a public GitHub issue for security vulnerabilities.**

Instead, please contact us directly:

- **Email**: hi@ukad-group.com
- **Subject**: [SECURITY] Freestore Vulnerability

### What to Include

When reporting a vulnerability, please include:

1. Description of the vulnerability
2. Steps to reproduce
3. Potential impact
4. Any suggested fixes (optional)

## Security Considerations

### Current Implementation Notes

This project is designed as a **starter template** for eCommerce applications. Before deploying to production, please review:

1. **Authentication**: `Jwt:SecretKey` signs the login tokens. The value in this repository is for local development only: outside Development the API refuses to start with it, or with a key shorter than 32 characters. Set your own random one (`Jwt__SecretKey`).

2. **Database**: SQLite is used for development. For production, migrate to SQLServer or PostgreSQL with proper security configurations.

3. **API Keys**: The demo data's API keys are public (they are written in this repository), so they are created only in Development and revoked at startup in any other environment (`Seed:DemoApiKeys` opts in, for a public demo site). Create your own keys in the admin for any real deployment. See [api/AGENTS.md](api/AGENTS.md#seeding).

4. **CORS**: Only the origins in `Cors:AllowedOrigins` may call the API from a browser, and the shipped values are local addresses. Set your own domains (`Cors__AllowedOrigins__0`).

5. **HTTPS**: Always use HTTPS in production environments.

6. **Input Validation**: While basic validation exists, review and enhance for your specific use case.

7. **Rate Limiting**: On by default: a limit on login attempts, the payment webhook, the anonymous cart and checkout, and image resizing, plus a ceiling per caller on everything else. Review the numbers (`RateLimiting` in `appsettings.json`) against your traffic, and behind a reverse proxy make sure the API can tell clients apart (`ClientIp` settings; private networks are trusted by default). See [api/AGENTS.md](api/AGENTS.md#rate-limiting).

### Umbraco Plugin (Ukad.Freestore)

If you install the Umbraco plugin, the following applies on top of the notes above. Details are in [umbraco/AGENTS.md](umbraco/AGENTS.md#security-considerations).

- **Where the API key lives.** The platform API key is stored in the Umbraco database (`umbracoKeyValue`) as plain text, not in `appsettings.json` and not encrypted. It never reaches the browser: the backoffice only learns whether a key is set. Anyone who can read the Umbraco database can read the key, so use one key per Umbraco site, restrict database access, and revoke the key in the platform admin if it leaks.
- **Photo provider connection string.** An Azure Blob connection string saved in the plugin (with the `Ukad.Freestore.AzureBlob` add-on) is encrypted with ASP.NET Core Data Protection. Persist the Data Protection key ring (and share it between instances if you run more than one), otherwise the value cannot be decrypted after a restart or redeploy.
- **Who can do what.** Every plugin endpoint requires a backoffice login and names an access tier. Changing plugin settings, running Test Connection, and managing payment providers need the Administrators group. Orders, carts, discounts and store options need access to the Freestore section. Product pages need access to the Content section. The plugin has no per-user tenant check: one API key serves every backoffice user, so these tiers are the only control. Grant the Freestore section only to people you would trust with that API key.
- **Test Connection.** The Test Connection buttons call the address typed into the form. The plugin refuses non-http(s) addresses, credentials in the URL, link-local and cloud-metadata addresses, and never follows redirects. Loopback and private-network addresses stay allowed because the API usually runs on a private network. Network egress rules on your side remain the real boundary.
- **Transport.** Point the plugin at the API over HTTPS whenever the API is not on the same host or private network.
- **Reporting.** Plugin vulnerabilities go through the same private contact as the rest of the project (see above).

### Passwords in Seed Data

The demo data includes test users with the password `password123`. It is seeded only in Development (or with `Seed:DemoData=true`); a deployment in any other environment starts with an empty database. In production:

- **Configure `Admin:Email` and `Admin:Password`** (supplied as `Admin__Email` / `Admin__Password`
  environment variables). That account is then the only one that can log in — the seeded users are
  deactivated on startup and the admin UI stops pre-filling credentials. Leaving them unset keeps any
  seeded demo accounts active, which is only appropriate for local development.
- Implement proper password policies
- Consider integrating with OAuth2/OIDC providers

## Supported Versions

| Version | Supported          |
| ------- | ------------------ |
| Latest  | :white_check_mark: |

## Contact

**UKAD**
- Website: https://ukad-group.com
- Email: hi@ukad-group.com
