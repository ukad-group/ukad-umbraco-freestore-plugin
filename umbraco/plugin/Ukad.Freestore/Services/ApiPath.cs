namespace Ukad.Freestore.Services;

/// <summary>
/// Puts a value into a Freestore API URL without letting it change the URL's shape.
///
/// Several values reach the API client from outside: the last segment of a storefront URL (already
/// percent-decoded by <c>GetAbsolutePathDecoded</c>, so <c>x%3Ffoo</c> arrives as <c>x?foo</c>), and
/// ids a backoffice request names. Interpolated raw, a <c>?</c>, <c>&amp;</c>, <c>#</c> or <c>/</c> in
/// one of them adds a query parameter or another path segment to the request the plugin sends with its
/// own API key. Every id, slug and market/tenant value goes through one of these two methods instead.
/// </summary>
internal static class ApiPath
{
    /// <summary>
    /// Escapes one path segment. Throws for an empty value, or one that is only dots: .NET collapses a
    /// <c>.</c> or <c>..</c> segment even when it is percent-encoded (<c>%2E%2E</c> included), so it
    /// cannot be sent as data — it would resolve to the parent path instead — and no id or slug is ever
    /// that. An empty segment is refused too, because <c>products/</c> is the list endpoint, not a
    /// lookup that found nothing.
    /// </summary>
    public static string Segment(string? value)
    {
        if (string.IsNullOrEmpty(value) || value is "." or "..")
            throw new ArgumentException("A URL path segment must not be empty, '.' or '..'.", nameof(value));

        return Uri.EscapeDataString(value);
    }

    /// <summary>Escapes one query-string value. A null value is sent as an empty one.</summary>
    public static string Query(string? value) => Uri.EscapeDataString(value ?? string.Empty);
}
