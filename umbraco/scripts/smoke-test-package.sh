#!/usr/bin/env bash
# Package smoke test (F34). Installs the packed Ukad.Freestore .nupkg - not a project
# reference - into a brand-new site made from Umbraco's own project template, starts it, and checks
# that the package arrived whole:
#
#   1. the site installs and starts with the package in it;
#   2. every web asset in the package is served under /App_Plugins/Freestore/;
#   3. the plugin's Management API is registered (401 without a login, where a missing route is 404);
#   4. both migrations ran: the Freestore section for Administrators, and the content schema (F19);
#   5. content can be published on the created types, and URLs under it that reach ProductContentFinder
#      before any API is configured answer 404, not 500;
#   6. nothing was logged as an error;
#   7. the photo providers: with the core package alone there are none and no Azure Storage assembly reaches
#      the site (Ukad.Freestore must not depend on it); with SMOKE_ADD_ON=1 the Ukad.Freestore.AzureBlob package
#      from the same folder is installed too, and its provider is registered.
#
# For 5 the script adds a start-up handler to the throwaway site (not to the package) that publishes a
# Store Root with one Category Page: without published content Umbraco answers every URL with its
# "no content yet" page, and the content finder never runs.
#
# Usage:  umbraco/scripts/smoke-test-package.sh <folder with the .nupkg> [work folder]
# Needs:  .NET 10 SDK, curl, unzip, and network access to nuget.org.
# Env:    UMBRACO_VERSION  Umbraco version to build the site on (default: the package's minimum, from the csproj)
#         SMOKE_PORT       HTTP port for the site (default 5299)
#         SMOKE_ADD_ON     1: also install Ukad.Freestore.AzureBlob, the one in the same folder (it has a version of its
#                          own, and its range of core versions must accept this Ukad.Freestore). Default 0
#
# It removes this package version from the NuGet global packages folder first, so a rebuilt package is
# never shadowed by an earlier one with the same version number.
set -euo pipefail

NUPKG_DIR=$(cd "${1:?usage: $0 <folder with the .nupkg> [work folder]}" && pwd)
if [ -n "${2:-}" ]; then mkdir -p "$2"; WORK=$(cd "$2" && pwd); else WORK=$(mktemp -d); fi
PORT=${SMOKE_PORT:-5299}
ADD_ON=${SMOKE_ADD_ON:-0}
BASE="http://127.0.0.1:$PORT"
SCRIPT_DIR=$(cd "$(dirname "$0")" && pwd)
CSPROJ="$SCRIPT_DIR/../plugin/Ukad.Freestore/Ukad.Freestore.csproj"
SITE="$WORK/SmokeSite"
LOG="$WORK/site.log"
SITE_PID=""

# [0-9]: the version follows the id, so Ukad.Freestore.AzureBlob.*.nupkg in the same folder is not picked up
PKG=$(ls "$NUPKG_DIR"/Ukad.Freestore.[0-9]*.nupkg 2>/dev/null | grep -v '\.symbols\.' | head -n 1 || true)
[ -n "$PKG" ] || { echo "::error::No Ukad.Freestore .nupkg in $NUPKG_DIR"; exit 1; }
VERSION=$(basename "$PKG" .nupkg)
VERSION=${VERSION#Ukad.Freestore.}
ADD_ON_VERSION=""
if [ "$ADD_ON" = "1" ]; then
    ADD_ON_PKG=$(ls "$NUPKG_DIR"/Ukad.Freestore.AzureBlob.[0-9]*.nupkg 2>/dev/null | grep -v '\.symbols\.' | head -n 1 || true)
    [ -n "$ADD_ON_PKG" ] || { echo "::error::No Ukad.Freestore.AzureBlob .nupkg in $NUPKG_DIR"; exit 1; }
    ADD_ON_VERSION=$(basename "$ADD_ON_PKG" .nupkg)
    ADD_ON_VERSION=${ADD_ON_VERSION#Ukad.Freestore.AzureBlob.}
fi
UMBRACO_VERSION=${UMBRACO_VERSION:-$(sed -nE 's/.*Include="Umbraco\.Cms[A-Za-z.]*" Version="\[([^,]+),.*/\1/p' "$CSPROJ" | head -n 1)}
[ -n "$UMBRACO_VERSION" ] || { echo "::error::Could not read the Umbraco version from $CSPROJ"; exit 1; }

failures=0
pass() { echo "  ok    $*"; }
fail() { echo "  FAIL  $*"; echo "::error::Package smoke test: $*"; failures=$((failures + 1)); }
abort() {
    echo "::error::Package smoke test: $*"
    [ -f "$LOG" ] && { echo "--- last lines of the site log ($LOG) ---"; tail -n 80 "$LOG"; }
    exit 1
}
stop_site() { if [ -n "$SITE_PID" ] && kill -0 "$SITE_PID" 2>/dev/null; then kill "$SITE_PID" 2>/dev/null || true; wait "$SITE_PID" 2>/dev/null || true; fi; }
trap stop_site EXIT

status_of() { curl -s -o /dev/null -w '%{http_code}' --max-time 30 "$BASE$1" || echo "000"; }

echo "Package:  $PKG ($VERSION)"
if [ "$ADD_ON" = "1" ]; then echo "Add-on:   Ukad.Freestore.AzureBlob $ADD_ON_VERSION"; fi
echo "Umbraco:  $UMBRACO_VERSION"
echo "Work dir: $WORK"

# --- A brand-new site from Umbraco's template, with the package from the folder -------------------
rm -rf "${SITE:?}" "${WORK:?}/templates" "${LOG:?}"
dotnet new install "Umbraco.Templates::$UMBRACO_VERSION" --debug:custom-hive "$WORK/templates" > /dev/null
dotnet new umbraco --debug:custom-hive "$WORK/templates" -n SmokeSite -o "$SITE" \
    --package-management PerProject --development-database-type SQLite \
    --friendly-name "Smoke Test" --email smoke@example.com --password "Smoke-Test-1234" \
    --no-restore > /dev/null

cat > "$SITE/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="smoke" value="$NUPKG_DIR" />
  </packageSources>
</configuration>
EOF

cat > "$SITE/SmokeContent.cs" <<'EOF'
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Ukad.Freestore.Services;

namespace SmokeSite;

public class SmokeContentComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
        => builder.AddNotificationHandler<UmbracoApplicationStartedNotification, SmokeContent>();
}

/// <summary>Publishes Smoke Store (storeRoot) > Electronics (categoryPage) on the types the package created.</summary>
public class SmokeContent(IContentService contentService, IEnumerable<IPhotoStorageProvider> photoProviders, ILogger<SmokeContent> logger)
    : INotificationHandler<UmbracoApplicationStartedNotification>
{
    public void Handle(UmbracoApplicationStartedNotification notification)
    {
        // Interpolated, not a template argument, so the log line has no quotes to match around
        logger.LogInformation($"SMOKE: photo providers: [{string.Join(",", photoProviders.Select(p => p.Key))}]");

        try
        {
            if (contentService.GetRootContent().Any())
                return;

            var store = contentService.Create("Smoke Store", Constants.System.Root, "storeRoot");
            store.SetValue("storeId", "market-1");
            contentService.Save(store);
            var storePublished = contentService.Publish(store, ["*"]);

            var category = contentService.Create("Electronics", store.Id, "categoryPage");
            category.SetValue("categoryId", "cat-1");
            contentService.Save(category);
            var categoryPublished = contentService.Publish(category, ["*"]);

            if (storePublished.Success && categoryPublished.Success)
                logger.LogInformation("SMOKE: content published");
            else
                logger.LogWarning("SMOKE: publishing failed: {Store} {Category}", storePublished.Result, categoryPublished.Result);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SMOKE: publishing failed");
        }
    }
}
EOF

GLOBAL_PACKAGES=$(dotnet nuget locals global-packages --list | sed -E 's/^global-packages: //')
rm -rf "${GLOBAL_PACKAGES:?}/ukad.freestore/${VERSION:?}"
if [ "$ADD_ON" = "1" ]; then rm -rf "${GLOBAL_PACKAGES:?}/ukad.freestore.azureblob/${ADD_ON_VERSION:?}"; fi

dotnet add "$SITE/SmokeSite.csproj" package Ukad.Freestore --version "$VERSION" > /dev/null
if [ "$ADD_ON" = "1" ]; then
    dotnet add "$SITE/SmokeSite.csproj" package Ukad.Freestore.AzureBlob --version "$ADD_ON_VERSION" > /dev/null
fi
dotnet build "$SITE/SmokeSite.csproj" --configuration Release > "$WORK/build.log" 2>&1 \
    || { tail -n 40 "$WORK/build.log"; abort "the site does not build with the package"; }

# --- Start it: unattended install on SQLite -------------------------------------------------------
(
    cd "$SITE"
    ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS="$BASE" \
        exec dotnet run --configuration Release --no-build --no-launch-profile
) > "$LOG" 2>&1 &
SITE_PID=$!

echo "Waiting for the site to start..."
# Watch the log and send no requests until start-up is done. On SQLite, Umbraco itself (without this package too)
# can hang on a first start when a request writes in the middle of it (SQLITE_BUSY_SNAPSHOT), which would fail this
# test at random. Our own migration takes its lock first; see AddCommerceSectionToAdminGroupMigration.
for _ in $(seq 1 240); do
    kill -0 "$SITE_PID" 2>/dev/null || abort "the site stopped while starting"
    grep -q -E "SMOKE: (content published|publishing failed)" "$LOG" && break
    sleep 1
done
grep -q -E "SMOKE: (content published|publishing failed)" "$LOG" || abort "the site did not finish starting within 4 minutes"
for _ in $(seq 1 30); do
    [ "$(status_of /umbraco)" = "200" ] && break
    sleep 1
done
[ "$(status_of /umbraco)" = "200" ] || abort "the backoffice does not answer after start-up"
plain_log=$(sed -E 's/\x1b\[[0-9;]*m//g' "$LOG")

echo "Checks:"
pass "the site installed and started with Ukad.Freestore $VERSION"

# 2. Every web asset in the package is served.
assets=0
while IFS= read -r asset; do
    assets=$((assets + 1))
    url="/App_Plugins/Freestore/${asset#staticwebassets/}"
    code=$(status_of "$url")
    [ "$code" = "200" ] || fail "$url answered $code"
done < <(unzip -Z1 "$PKG" | grep '^staticwebassets/.*[^/]$')
[ "$assets" -gt 0 ] || fail "the package contains no web assets"
curl -s --max-time 30 "$BASE/App_Plugins/Freestore/umbraco-package.json" | grep -q '"name": *"Freestore for Umbraco"' \
    && pass "all $assets web assets are served, umbraco-package.json among them" \
    || fail "umbraco-package.json is not served or not the Freestore for Umbraco manifest"

# 3. The Management API controllers are registered.
code=$(status_of /umbraco/management/api/freestore/settings)
[ "$code" = "401" ] && pass "the plugin's Management API answers 401 without a login" \
    || fail "GET /umbraco/management/api/freestore/settings answered $code, expected 401"

# 4. Both migrations ran.
grep -q "At freestore-add-section-to-admin-v1" <<< "$plain_log" \
    && pass "the Freestore section was added to the Administrators group" \
    || fail "the start-up migration (Freestore section for Administrators) did not complete"
grep -q "Freestore: created data types \[Product Picker, Category Picker, Store Picker\] and document types \[productPage, categoryPage, storeRoot\]" <<< "$plain_log" \
    && pass "the content schema was created (F19)" \
    || fail "the content schema migration did not create the data types and document types"

# 5. Content on the created types; URLs under it go through ProductContentFinder with no API configured.
grep -q "SMOKE: content published" <<< "$plain_log" \
    && pass "a Store Root and a Category Page were published on the created document types" \
    || fail "could not publish content on the created document types (see SMOKE: in the log)"
for url in /no-such-product /electronics/no-such-product /no-such-category/no-such-product; do
    code=$(status_of "$url")
    [ "$code" = "404" ] && pass "$url answers 404" || fail "$url answered $code, expected 404"
done

# 6. Nothing logged as an error.
errors=$(grep -E '^\[[0-9:]+ (ERR|FTL)\]' <<< "$plain_log" || true)
[ -z "$errors" ] && pass "no errors in the log" || { fail "errors were logged:"; echo "$errors"; }

# 7. Photo providers, and whether the Azure Storage SDK reached the site.
azure_dlls=$(find "$SITE/bin/Release" -name 'Azure.Storage.*.dll' 2>/dev/null || true)
if [ "$ADD_ON" = "1" ]; then
    grep -q "SMOKE: photo providers: \[azure-blob\]" <<< "$plain_log" \
        && pass "Ukad.Freestore.AzureBlob registered the azure-blob photo provider" \
        || fail "the azure-blob photo provider is not registered with Ukad.Freestore.AzureBlob installed (see SMOKE: in the log)"
    grep -q "Azure.Storage.Blobs.dll" <<< "$azure_dlls" \
        && pass "the add-on brought the Azure Storage SDK" \
        || fail "Azure.Storage.Blobs.dll is not in the site's output with the add-on installed"
else
    grep -q "SMOKE: photo providers: \[\]" <<< "$plain_log" \
        && pass "no photo provider is registered by Ukad.Freestore alone" \
        || fail "expected no photo provider without the add-on (see SMOKE: in the log)"
    [ -z "$azure_dlls" ] \
        && pass "no Azure Storage assembly reached the site" \
        || { fail "Ukad.Freestore brought Azure Storage assemblies into the site:"; echo "$azure_dlls"; }
fi

if [ "$failures" -gt 0 ]; then
    echo "--- site log: $LOG ---"
    exit 1
fi
echo "Package smoke test passed."
