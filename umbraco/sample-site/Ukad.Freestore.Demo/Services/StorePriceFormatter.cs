using System.Globalization;
using Ukad.Freestore.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Ukad.Freestore.Demo.Services;

/// <summary>
/// Formats prices in the currency of the store being shopped, as the store is set up on the
/// platform: its active currency, and that currency's culture and format template when the store
/// configured them (Freestore → store → Options → Currencies). Read once per store and cached for a
/// few minutes, so a page with many prices costs no extra API calls.
/// </summary>
public class StorePriceFormatter
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly ICommerceApiClient _api;
    private readonly ICommerceSettingsService _settings;
    private readonly IMemoryCache _cache;

    public StorePriceFormatter(ICommerceApiClient api, ICommerceSettingsService settings, IMemoryCache cache)
    {
        _api = api;
        _settings = settings;
        _cache = cache;
    }

    /// <summary>
    /// The price format of a store. With no store id, the market in Freestore Settings is used; with
    /// neither, or when the platform can't be reached, prices are shown as plain numbers.
    /// </summary>
    public async Task<StorePrices> ForStoreAsync(string? marketId)
    {
        if (string.IsNullOrWhiteSpace(marketId))
            marketId = (await _settings.GetSettingsAsync())?.MarketId;
        if (string.IsNullOrWhiteSpace(marketId))
            return StorePrices.Create(null, null, null);

        var key = "freestore-demo:prices:" + marketId;
        if (_cache.TryGetValue(key, out StorePrices? cached) && cached != null)
            return cached;

        var currencies = await _api.GetCurrenciesAsync(marketId);
        var code = currencies.ActiveCode;
        var configured = currencies.Currencies.FirstOrDefault(c =>
            string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
        var prices = StorePrices.Create(code, configured?.Culture, configured?.FormatTemplate);

        // A failed read has no currency: don't keep plain numbers for minutes after one hiccup.
        if (!string.IsNullOrEmpty(code))
            _cache.Set(key, prices, CacheFor);

        return prices;
    }
}

/// <summary>How one store shows its prices.</summary>
public sealed class StorePrices
{
    private readonly CultureInfo _culture;
    private readonly NumberFormatInfo _numberFormat;
    private readonly string? _template;

    private StorePrices(string? currencyCode, CultureInfo culture, NumberFormatInfo numberFormat, string? template)
    {
        CurrencyCode = currencyCode;
        _culture = culture;
        _numberFormat = numberFormat;
        _template = template;
    }

    /// <summary>The store's ISO 4217 currency code, or null when it isn't known.</summary>
    public string? CurrencyCode { get; }

    public string Format(decimal amount)
    {
        if (_template != null)
        {
            try
            {
                return string.Format(_culture, _template, amount);
            }
            catch (FormatException)
            {
                // A template the admin mistyped: fall back to the culture's currency format.
            }
        }

        return amount.ToString("C", _numberFormat);
    }

    /// <summary>
    /// Builds the format. A configured culture formats the numbers; without one, the page's own
    /// culture does. The symbol is always the store currency's, so a store selling in euros on an
    /// English page shows "€", and one with no known currency shows the number alone.
    /// </summary>
    public static StorePrices Create(string? currencyCode, string? cultureName, string? formatTemplate)
    {
        var code = string.IsNullOrWhiteSpace(currencyCode) ? null : currencyCode.Trim().ToUpperInvariant();
        var culture = TryGetCulture(cultureName) ?? CultureInfo.CurrentCulture;
        var numberFormat = (NumberFormatInfo)culture.NumberFormat.Clone();

        if (code == null)
        {
            numberFormat.CurrencySymbol = string.Empty;
            numberFormat.CurrencyPositivePattern = 0;
            numberFormat.CurrencyNegativePattern = 1;
        }
        else if (CurrencyOf(culture) != code && CurrencySymbols.TryGet(code, out var currency))
        {
            // The symbol and the number of decimals belong to the currency (yen has none).
            numberFormat.CurrencySymbol = currency.Symbol;
            numberFormat.CurrencyDecimalDigits = currency.DecimalDigits;
        }
        else if (CurrencyOf(culture) != code)
        {
            numberFormat.CurrencySymbol = code;
        }

        // "kr 99.00" and "CHF 99.00" read better than "kr99.00": keep a space next to a word-like symbol.
        if (numberFormat.CurrencySymbol.Length > 0 && numberFormat.CurrencySymbol.All(char.IsLetter))
        {
            numberFormat.CurrencyPositivePattern = numberFormat.CurrencyPositivePattern switch
            {
                0 => 2, // "$n" → "$ n"
                1 => 3, // "n$" → "n $"
                var pattern => pattern
            };
            numberFormat.CurrencyNegativePattern = numberFormat.CurrencyNegativePattern switch
            {
                0 => 14, // "($n)" → "($ n)"
                1 => 9,  // "-$n" → "-$ n"
                2 => 12, // "$-n" → "$ -n"
                3 => 11, // "$n-" → "$ n-"
                4 => 15, // "(n$)" → "(n $)"
                5 => 8,  // "-n$" → "-n $"
                6 => 13, // "n-$" → "n- $"
                7 => 10, // "n$-" → "n $-"
                var pattern => pattern
            };
        }

        var template = string.IsNullOrWhiteSpace(formatTemplate) ? null : formatTemplate;
        return new StorePrices(code, culture, numberFormat, template);
    }

    private static CultureInfo? TryGetCulture(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            // Predefined only: on ICU any well-formed name "exists", with invariant data behind it.
            var culture = CultureInfo.GetCultureInfo(name.Trim(), predefinedOnly: true);
            return culture.Equals(CultureInfo.InvariantCulture) ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static string? CurrencyOf(CultureInfo culture)
    {
        if (culture.IsNeutralCulture || culture.Equals(CultureInfo.InvariantCulture)) return null;
        try
        {
            return new RegionInfo(culture.Name).ISOCurrencySymbol;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Currency symbols and decimals by ISO 4217 code, from .NET's own culture data. Where several
/// countries use a currency, the one the code is named after wins (USD → US "$", GBP → GB "£"),
/// then English names. A code .NET doesn't know is shown as the code itself.
/// </summary>
internal static class CurrencySymbols
{
    private static readonly Lazy<Dictionary<string, (string Symbol, int DecimalDigits)>> Currencies = new(Build);

    public static bool TryGet(string code, out (string Symbol, int DecimalDigits) currency) =>
        Currencies.Value.TryGetValue(code, out currency);

    private static Dictionary<string, (string Symbol, int DecimalDigits)> Build()
    {
        var regions = new List<(CultureInfo Culture, RegionInfo Region)>();
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                regions.Add((culture, new RegionInfo(culture.Name)));
            }
            catch (ArgumentException)
            {
                // A culture with no region data: nothing to learn from it.
            }
        }

        return regions
            .Where(r => r.Region.ISOCurrencySymbol.Length == 3 && r.Region.CurrencySymbol.Length > 0)
            .GroupBy(r => r.Region.ISOCurrencySymbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key.ToUpperInvariant(),
                g =>
                {
                    var home = g
                        .OrderByDescending(r => g.Key.StartsWith(r.Region.TwoLetterISORegionName, StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(r => r.Culture.TwoLetterISOLanguageName == "en")
                        .ThenBy(r => r.Culture.Name, StringComparer.Ordinal)
                        .First();
                    return (home.Region.CurrencySymbol, home.Culture.NumberFormat.CurrencyDecimalDigits);
                },
                StringComparer.OrdinalIgnoreCase);
    }
}
