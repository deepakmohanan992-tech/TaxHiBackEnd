namespace TaxHi.Infrastructure.Helpers;

internal static class SearchHelper
{
    /// <summary>
    /// <paramref name="baseUrl"/> + <paramref name="path"/> with exactly one slash between them. An absolute http(s)
    /// <paramref name="path"/> is returned as it is; a blank path or base URL returns <paramref name="path"/> unchanged.
    /// </summary>
    public static string? CombineUrl(string? baseUrl, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(baseUrl)) return path;
        path = path.Trim();
        if (IsAbsoluteHttpUrl(path)) return path;
        return baseUrl.Trim().TrimEnd('/') + "/" + path.TrimStart('/');
    }

    public static bool IsAbsoluteHttpUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static string? NormalizeKeyword(string? keyword) =>
        string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();

    /// <summary>
    /// Converts a list of IDs to a comma-separated string (e.g. "1,2,3") for the stored procedure,
    /// or null when no IDs were supplied.
    /// </summary>
    public static string? ToCsv(IEnumerable<int>? ids)
    {
        var distinct = ids?.Distinct().ToList();
        return distinct is { Count: > 0 } ? string.Join(',', distinct) : null;
    }
}