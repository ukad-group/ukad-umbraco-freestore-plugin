using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Freestore.Data.Entities;

namespace Freestore.Data;

/// <summary>
/// A product's URL slug (F08): lowercase <c>a-z</c>, <c>0-9</c> and single hyphens, unique among the live products of
/// one store (tenant + market). A soft-deleted product frees its slug. All versions of a product carry the same slug,
/// so it identifies the product, not a version.
/// </summary>
public static class ProductSlugs
{
    public const int MaxLength = 80;
    private const string Fallback = "product";

    /// <summary>
    /// The slug form of <paramref name="text"/>: accents folded (é → e), everything that is not a letter or digit
    /// turned into one hyphen, no leading or trailing hyphen. Empty when nothing usable is left (e.g. only
    /// non-Latin letters), so the caller decides what to do then.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        var pendingHyphen = false;
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;

            var lower = char.ToLowerInvariant(ch);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (pendingHyphen && sb.Length > 0) sb.Append('-');
                pendingHyphen = false;
                sb.Append(lower);
            }
            else
            {
                pendingHyphen = true;
            }
        }

        var slug = sb.ToString();
        if (slug.Length > MaxLength) slug = slug[..MaxLength].TrimEnd('-');
        return slug;
    }

    /// <summary>
    /// The slug to give a product with this <paramref name="wanted"/> text (its slug, or its name when it has none),
    /// made unique with <c>-2</c>, <c>-3</c>… when <paramref name="isTaken"/> says it is used.
    /// </summary>
    public static string MakeUnique(string? wanted, Func<string, bool> isTaken)
    {
        var baseSlug = Normalize(wanted);
        if (baseSlug.Length == 0) baseSlug = Fallback;

        var candidate = baseSlug;
        for (var n = 2; isTaken(candidate); n++)
        {
            var suffix = "-" + n;
            candidate = (baseSlug.Length + suffix.Length > MaxLength ? baseSlug[..(MaxLength - suffix.Length)].TrimEnd('-') : baseSlug) + suffix;
        }

        return candidate;
    }

    public static bool IsLive(Product product) => !product.Status.Equals("deleted", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gives a slug to every product row that has none: rows saved before slugs existed, and the seeded demo
    /// products. The slug comes from the current version's name and is shared by all its versions. Safe to run on
    /// every start: a product that already has a slug is left alone, and its slug counts as taken.
    /// </summary>
    public static int Backfill(FreestoreDbContext context)
    {
        var rows = context.Products.ToList();
        if (!rows.Any(p => string.IsNullOrEmpty(p.Slug))) return 0;

        // Slugs already in use, per store, by every product (a deleted one too: backfilling must not make a later
        // reactivation collide).
        var taken = new Dictionary<(string Tenant, string Market), HashSet<string>>();
        HashSet<string> TakenIn(Product p)
        {
            if (!taken.TryGetValue((p.TenantId, p.MarketId), out var set))
                taken[(p.TenantId, p.MarketId)] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }

        foreach (var p in rows.Where(p => p.IsCurrentVersion && !string.IsNullOrEmpty(p.Slug)))
            TakenIn(p).Add(p.Slug!);

        var assigned = 0;
        foreach (var product in rows.GroupBy(p => p.Id))
        {
            var current = product.FirstOrDefault(p => p.IsCurrentVersion) ?? product.OrderByDescending(p => p.Version).First();
            var slug = current.Slug;
            if (string.IsNullOrEmpty(slug))
            {
                var set = TakenIn(current);
                slug = MakeUnique(current.Name, set.Contains);
                set.Add(slug);
            }

            foreach (var row in product.Where(r => string.IsNullOrEmpty(r.Slug)))
            {
                row.Slug = slug;
                assigned++;
            }
        }

        context.SaveChanges();
        return assigned;
    }
}
