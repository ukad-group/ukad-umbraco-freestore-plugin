using Freestore.Data;
using Freestore.Data.Common;
using Freestore.Data.Encryption;
using Freestore.Api.Authentication;
using Freestore.Api.Logging;
using Freestore.Api.RateLimiting;
using Freestore.Api.Seeding;
using Freestore.Payment;
using Freestore.Payment.Providers.NetsEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

// Keep the most recent log lines in memory so GET /api/v1/admin/logs can serve them to an operator
// who has no console — what reaches the buffer is configured separately under Logging:Memory.
builder.Logging.AddMemoryLogger(builder.Configuration.GetSection("Logging:Memory"));

// Add DbContext
builder.Services.AddDbContext<FreestoreDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// Configure JWT Authentication
JwtSecretCheck.Validate(builder.Configuration, builder.Environment); // not the repository's key outside Development
var jwtSettings = builder.Configuration.GetSection("Jwt");
var secretKey = jwtSettings["SecretKey"]!;
var issuer = jwtSettings["Issuer"]!;
var audience = jwtSettings["Audience"]!;

// Configure dual authentication: JWT (for admin) + API Key (for showcase/integrations)
builder.Services.AddAuthentication(options =>
{
    // Default to JWT for admin endpoints
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = issuer,
        ValidAudience = audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
        ClockSkew = TimeSpan.Zero // Remove default 5 minute clock skew
    };

    // Support cookies for JWT token
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            // Check if token is in cookie
            if (context.Request.Cookies.ContainsKey("auth-token"))
            {
                context.Token = context.Request.Cookies["auth-token"];
            }
            return Task.CompletedTask;
        }
    };
})
.AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
    ApiKeyAuthenticationDefaults.AuthenticationScheme,
    options => { });

// Configure authorization policies
builder.Services.AddAuthorization(options =>
{
    // Default policy: require either JWT or API Key
    options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, ApiKeyAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .Build();

    // Admin-only policy: require JWT (not API keys)
    options.AddPolicy("AdminOnly", policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
    });

    // The operator of the whole platform: a superadmin login, for what is not split by tenant (the logs)
    options.AddPolicy("SuperAdminOnly", policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
        policy.RequireRole(UserRoles.SuperAdmin);
    });

    // Admin backoffice OR a valid API key — for endpoints the Umbraco plugin manages via its
    // API key (which AdminOnly rejects, being JWT-only). Requires an authenticated caller.
    options.AddPolicy("AdminOrApiKey", policy =>
    {
        policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, ApiKeyAuthenticationDefaults.AuthenticationScheme);
        policy.RequireAuthenticatedUser();
    });
});

// Add services to the container
builder.Services.AddControllers();

// Request limits (F11): login, webhook, anonymous storefront writes, image resizing, plus a ceiling per caller.
builder.Services.AddApiRateLimiting();

// Payments: generic provider infrastructure + the concrete providers we ship. Each provider
// self-registers its own dependencies; add a line here to enable another one.
builder.Services.AddPaymentProviders();
builder.Services.AddNetsEasyPaymentProvider();

// Add Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "Freestore API",
        Version = "v1",
        Description = "API server for Freestore. " +
                      "Provides endpoints for products, categories, cart, orders, tenants, markets, and admin operations.",
        Contact = new Microsoft.OpenApi.OpenApiContact
        {
            Name = "UKAD Development Team"
        }
    });

    // Include XML comments for better documentation
    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath);
    }
});

// Add CORS (Cors:AllowedOrigins in config / Cors__AllowedOrigins__N in env)
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ??
    [
        "http://localhost:5173",
        "http://localhost:5174",
        "http://localhost:5175",
        "http://localhost:5176",
        "http://localhost:5025",
        "http://localhost:8640"
    ];

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(corsOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

var app = builder.Build();

// Payment provider secrets are encrypted in the database with a key that lives in configuration
// (Secrets__MasterKey, however the host supplies it: env var, k8s secret, an Azure app setting that
// points into Key Vault). This must be set before the first database access below.
ISecretProtector secretProtector;
try
{
    secretProtector = SecretProtectorFactory.Create(
        builder.Configuration["Secrets:MasterKey"],
        builder.Configuration.GetSection("Secrets:PreviousKeys").Get<string[]>());
}
catch (SecretProtectionException ex)
{
    // A key that is set but unusable must stop the start: carrying on would store secrets in plain text
    // while the operator believes they are encrypted.
    throw new InvalidOperationException($"Invalid secrets configuration. {ex.Message}", ex);
}

SecretProtection.Configure(secretProtector, app.Logger);

if (!secretProtector.IsEnabled)
{
    app.Logger.LogWarning(
        "No Secrets:MasterKey configured - payment provider secrets are stored unencrypted in the database. " +
        "Generate a key with 'openssl rand -base64 32' and set it as Secrets__MasterKey.");
}

// Initialize database
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<FreestoreDbContext>();

    // Ensure database is created
    context.Database.EnsureCreated();

    // Additive column upgrades for an already-existing freestore.db (EnsureCreated is a no-op there)
    SchemaUpgrader.EnsureOrderPaymentFeeColumns(context);
    SchemaUpgrader.EnsurePaymentWebhookSchema(context);
    SchemaUpgrader.EnsureCartSchema(context);
    SchemaUpgrader.EnsureOrderStatusMarketColumn(context);
    SchemaUpgrader.EnsureApiKeyHashIndex(context);
    SchemaUpgrader.EnsureProductSlugColumn(context);

    // Seed data: the demo data and the public demo API keys only where the host allows them (Development by
    // default, anything else needs Seed:DemoData / Seed:DemoApiKeys). A production database starts empty and
    // gets its administrator from Admin:Email / Admin:Password.
    var seedOptions = SeedSettings.Resolve(builder.Configuration, app.Environment);
    DatabaseSeeder.SeedDatabase(context, seedOptions);

    // Products saved before slugs existed, and the seeded ones, get theirs (F08).
    ProductSlugs.Backfill(context);

    if (!app.Environment.IsDevelopment())
    {
        if (seedOptions.DemoData)
            app.Logger.LogWarning("Demo data is enabled outside Development (Seed:DemoData).");
        if (seedOptions.DemoApiKeys)
            app.Logger.LogWarning(
                "Public demo API keys are enabled outside Development (Seed:DemoApiKeys): anyone who has read the repository can use them.");
    }

    // Keys seeded as hash_of_<key> (the raw key) are rewritten as SHA-256; the handler no longer accepts that form.
    var convertedKeys = DatabaseSeeder.MigrateLegacyApiKeyHashes(context);
    if (convertedKeys > 0)
    {
        app.Logger.LogInformation("Converted {Count} API key(s) from the legacy hash_of_ format to SHA-256.", convertedKeys);
    }

    // The demo API keys are public: they are written in the repository. Wherever they are not allowed, any key a
    // database holds (seeded before this gate existed, or in Development and deployed since) is closed on every start.
    if (!seedOptions.DemoApiKeys)
    {
        var revokedKeys = DatabaseSeeder.RevokePublicSeedKeys(context);
        if (revokedKeys.Count > 0)
        {
            app.Logger.LogWarning(
                "Revoked {Count} public demo API key(s) found in the database: {Keys}. They are in the repository, so anyone could use them. " +
                "If something still depends on them, set Seed:DemoApiKeys=true (Seed__DemoApiKeys) and restart: the keys revoked here are restored.",
                revokedKeys.Count,
                string.Join(", ", revokedKeys.Select(k => $"{k.Id} ({k.Name})")));
        }
    }
    else
    {
        // The way back: a deployment that revoked them and then opted in gets exactly those keys back.
        var restoredKeys = DatabaseSeeder.RestorePublicSeedKeys(context);
        if (restoredKeys.Count > 0)
        {
            app.Logger.LogWarning(
                "Restored {Count} public demo API key(s) that an earlier start had revoked, because Seed:DemoApiKeys is on: {Keys}.",
                restoredKeys.Count,
                string.Join(", ", restoredKeys.Select(k => $"{k.Id} ({k.Name})")));
        }
    }

    // With a key configured, provider settings stored in plain text (or under a previous key) are
    // re-encrypted under the current one. Repeatable; does nothing without a key.
    var secretsMigration = PaymentSecretsMigration.Run(context);
    if (secretsMigration.Rewritten > 0)
    {
        app.Logger.LogInformation(
            "Encrypted the payment provider settings of {Count} market(s) under the configured master key.",
            secretsMigration.Rewritten);
    }
    if (secretsMigration.Unreadable > 0)
    {
        app.Logger.LogError(
            "{Count} stored payment provider setting(s) cannot be decrypted with the configured keys and are treated " +
            "as not configured. If the key was changed, add the old one to Secrets:PreviousKeys.",
            secretsMigration.Unreadable);
    }

    // A deployment that configures Admin:Email/Admin:Password gets that account and nothing else;
    // without them the seeded demo logins stay active, which is what local development wants.
    var configuredAdmin = DatabaseSeeder.ApplyConfiguredAdmin(
        context,
        builder.Configuration["Admin:Email"],
        builder.Configuration["Admin:Password"]);

    if (!configuredAdmin)
    {
        // A secret store can go missing without an error (an optional Kubernetes secret, a lost .env), so say so.
        if (context.Users.Any(u => u.IsActive && u.CreatedBy == "system"))
        {
            app.Logger.LogWarning(
                "No Admin:Email/Admin:Password configured - the seeded demo users (password123) remain active.");
        }
        else if (!context.Users.Any(u => u.IsActive))
        {
            app.Logger.LogWarning(
                "No Admin:Email/Admin:Password configured and the database has no active user - nobody can log in. " +
                "Set Admin:Email and Admin:Password (Admin__Email / Admin__Password), or Seed:DemoData=true for demo data.");
        }
    }

    // Per-market status codes are only unique once the seeder has re-pointed every row at its market.
    SchemaUpgrader.EnsureOrderStatusUniqueIndex(context);
}

// Initialize DataStore with DbContextOptions (factory pattern for thread safety)
var dbContextOptions = new DbContextOptionsBuilder<FreestoreDbContext>()
    .UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection"))
    .Options;
DataStore.Instance.InitializeDatabase(dbContextOptions);

// Configure the HTTP request pipeline

// Behind a reverse proxy this process is handed plain HTTP from the proxy's address. Take the scheme and the
// address the client really used from X-Forwarded-Proto and X-Forwarded-For, but only when the request came
// from a proxy we trust (ClientIp:* settings; private networks by default). The scheme ends up in the URLs of
// uploaded images, the address in the rate limiter.
// X-Forwarded-Host is not read: the proxy passes the original Host header on, and honouring the other one
// would let a request talk us into generating URLs for someone else's host.
app.UseTrustedProxyHeaders();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "Freestore API v1");
    options.RoutePrefix = "swagger"; // Serve Swagger UI at /swagger
    options.DocumentTitle = "Freestore API - Swagger UI";
});

app.UseCors();

app.UseAuthentication();
app.UseAuthorization();

var uploadPath = Path.Combine(builder.Environment.ContentRootPath, "uploads");
if (!Directory.Exists(uploadPath))
{
    Directory.CreateDirectory(uploadPath);
}

// Enable static file serving for uploaded images with caching
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploadPath),
    RequestPath = "/uploads",
    OnPrepareResponse = ctx =>
    {
        // Cache images for 7 days (604800 seconds)
        ctx.Context.Response.Headers.Append("Cache-Control", "public,max-age=604800");
        ctx.Context.Response.Headers.Append("Expires", DateTime.UtcNow.AddDays(7).ToString("R"));
    }
});

// After the static files (cached, cheap) and after authentication, so callers are counted as who they are.
app.UseApiRateLimiting();

app.MapControllers();

app.Run();

// Lets Freestore.Api.Tests host the real pipeline through WebApplicationFactory<Program>; top-level
// statements otherwise generate an internal Program class.
public partial class Program { }
