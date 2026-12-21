using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Country codes from a free, keyless external source: by default the open-source "countries-list" dataset (MIT) on the
/// jsDelivr CDN, set by CountryCodesApi:Url. Its shape is { "IN": { "name": "India", "phone": [91], ... }, ... }.
/// The list is cached for CountryCodesApi:CacheHours; when the source cannot be reached the last good list is served,
/// and only when there has never been one is the response 503 (the UI then falls back to +91).
/// </summary>
public sealed class CountryCodeService : ICountryCodeService
{
    public const string Section = "CountryCodesApi";
    public const string DefaultUrl = "https://cdn.jsdelivr.net/npm/countries-list@3.4.1/countries.min.json";
    private const string CacheKey = "lookup:country-codes";
    private const string LastGoodCacheKey = "lookup:country-codes:last-good";
    private const string IndiaIsoCode = "IN";

    // One fetch at a time, so a cold cache under load makes a single outbound call.
    private static readonly SemaphoreSlim FetchLock = new(1, 1);

    private readonly HttpClient _client;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CountryCodeService> _logger;

    public CountryCodeService(HttpClient client, IMemoryCache cache, IConfiguration configuration, ILogger<CountryCodeService> logger)
    {
        _client = client;
        _cache = cache;
        _configuration = configuration;
        _logger = logger;
        _client.Timeout = ApiSettings.HttpTimeout(configuration, Section);
    }

    public async Task<CommonResponse<IReadOnlyList<SelectedItems>>> GetCountryCodesAsync(CancellationToken cancellationToken = default)
    {
        var countries = await GetCountriesAsync(cancellationToken);
        if (countries is null || countries.Count == 0)
            return ResponseFactory.Failure<IReadOnlyList<SelectedItems>>(
                StatusCodes.Status503ServiceUnavailable, "Country codes are not available right now.", "COUNTRY_CODES_UNAVAILABLE");

        // A new list on each call, so callers cannot change the cached data.
        IReadOnlyList<SelectedItems> items = countries
            .Select((country, index) => new SelectedItems { Id = index + 1, Value = $"{country.Name} ({country.DialCode})" })
            .ToList();
        return ResponseFactory.Success(items, "Country codes retrieved successfully.");
    }

    private async Task<IReadOnlyList<Country>?> GetCountriesAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CacheKey, out IReadOnlyList<Country>? cached) && cached is not null) return cached;

        await FetchLock.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(CacheKey, out cached) && cached is not null) return cached;

            var countries = await FetchAsync(cancellationToken);
            if (countries.Count > 0)
            {
                var hours = _configuration.GetValue<int?>($"{Section}:CacheHours") is > 0 and var h ? h : 24;
                _cache.Set(CacheKey, countries, TimeSpan.FromHours(hours));
                _cache.Set(LastGoodCacheKey, countries, new MemoryCacheEntryOptions { Priority = CacheItemPriority.NeverRemove });
                return countries;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Country codes could not be loaded from {Url}.", SourceUrl);
        }
        finally
        {
            FetchLock.Release();
        }

        return _cache.TryGetValue(LastGoodCacheKey, out IReadOnlyList<Country>? lastGood) ? lastGood : null;
    }

    private string SourceUrl => _configuration[$"{Section}:Url"] is { Length: > 0 } url ? url : DefaultUrl;

    private async Task<IReadOnlyList<Country>> FetchAsync(CancellationToken cancellationToken)
    {
        using var response = await _client.GetAsync(SourceUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Country codes source {Url} answered {StatusCode}.", SourceUrl, (int)response.StatusCode);
            return [];
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return Parse(document.RootElement);
    }

    /// <summary>Countries with a name and a dial code: India first, then by name. Malformed entries are skipped.</summary>
    internal static IReadOnlyList<Country> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];

        var countries = new List<Country>();
        foreach (var entry in root.EnumerateObject())
        {
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Object) continue;
            var name = value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(name) || !value.TryGetProperty("phone", out var phone)) continue;
            if (FirstDialCode(phone) is not { } dialCode) continue;
            countries.Add(new Country(entry.Name.Trim().ToUpperInvariant(), name, dialCode));
        }

        return countries
            .OrderBy(c => c.IsoCode == IndiaIsoCode ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // "phone" is an array of numbers (e.g. [91], [1809, 1829]); the first is the country's main code.
    private static string? FirstDialCode(JsonElement phone)
    {
        var first = phone.ValueKind switch
        {
            JsonValueKind.Array => phone.EnumerateArray().FirstOrDefault(),
            _ => phone
        };
        var digits = first.ValueKind switch
        {
            JsonValueKind.Number when first.TryGetInt32(out var number) && number > 0 => number.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => new string((first.GetString() ?? string.Empty).Where(char.IsAsciiDigit).ToArray()),
            _ => string.Empty
        };
        if (digits.Length is 0 or > 7) return null;
        // North American Numbering Plan areas (+1 and a 3-digit area code) read as "+1 684".
        return digits.Length == 4 && digits[0] == '1' ? $"+1 {digits[1..]}" : $"+{digits}";
    }

    internal sealed record Country(string IsoCode, string Name, string DialCode);
}
