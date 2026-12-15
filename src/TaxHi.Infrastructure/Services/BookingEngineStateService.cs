using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Vendor state restrictions for the booking engine. A vendor with no active TaxhiBEStatesForBookingEngine rows is unrestricted,
/// so every existing flow is unchanged until a state is configured.
/// </summary>
public sealed class BookingEngineStateService(
    IBookingEngineStateRepository repository,
    IGoogleMapsService mapsService,
    IMemoryCache cache,
    ILogger<BookingEngineStateService>? logger = null) : IBookingEngineStateService
{
    private static readonly TimeSpan PlaceStateCacheTime = TimeSpan.FromHours(6);
    // Rows are edited manually in SQL Server, so a short cache keeps those edits visible within a minute.
    private static readonly TimeSpan VendorStatesCacheTime = TimeSpan.FromSeconds(60);

    // ------------------------------------------------------------------ read

    public async Task<CommonResponse<IReadOnlyList<BookingEngineState>>> GetStatesAsync(int? vendorId, bool activeOnly, CancellationToken cancellationToken = default)
    {
        if (VendorError<IReadOnlyList<BookingEngineState>>(vendorId) is { } error) return error;
        var states = activeOnly
            ? await GetActiveStatesAsync(vendorId, cancellationToken)
            : await repository.GetByVendorAsync(vendorId!.Value, activeOnly: false, cancellationToken);
        return ResponseFactory.Success(states, states.Count == 0 ? "No states are configured for this vendor." : "States retrieved successfully.");
    }

    public async Task<IReadOnlyList<BookingEngineState>> GetActiveStatesAsync(int? vendorId, CancellationToken cancellationToken = default)
    {
        if (vendorId is not > 0) return [];

        var key = VendorStatesKey(vendorId.Value);
        if (cache.TryGetValue(key, out IReadOnlyList<BookingEngineState>? cached) && cached is not null) return cached;

        IReadOnlyList<BookingEngineState> states;
        try
        {
            states = await repository.GetByVendorAsync(vendorId.Value, activeOnly: true, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            // Table or procedure not deployed yet: behave exactly as before the feature (no restriction) instead of failing bookings.
            logger?.LogWarning(ex, "TaxhiBEStatesForBookingEngine is not deployed (SQL error {Number}); vendor {VendorId} is treated as unrestricted.", ex.Number, vendorId);
            return [];
        }

        cache.Set(key, states, VendorStatesCacheTime);
        return states;
    }

    private static string VendorStatesKey(int vendorId) => "vendor-states:" + vendorId;

    // ------------------------------------------------------------------ validation

    /// <summary>
    /// Vendors may pick locations in any area: configured states no longer restrict pickup or drop locations,
    /// so this never rejects. Kept so existing callers (search, booking, route) need no change.
    /// </summary>
    public Task<(string Message, string Code)?> ValidateLocationsAsync(
        int? vendorId, IReadOnlyList<LocationToValidate> locations, CancellationToken cancellationToken = default) =>
        Task.FromResult<(string Message, string Code)?>(null);

    public async Task<string?> ResolveStateAsync(
        int? vendorId, string? placeId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(placeId) && await GetPlaceStateAsync(placeId.Trim(), cancellationToken) is { } state)
            return MatchConfiguredState(state, await GetActiveStatesAsync(vendorId, cancellationToken));

        if (latitude is not { } lat || longitude is not { } lng) return null;

        // State viewports overlap, so coordinates decide only when exactly one configured state contains them.
        var containing = (await GetActiveStatesAsync(vendorId, cancellationToken)).Where(s => s.Contains(lat, lng)).ToList();
        return containing.Count == 1 ? containing[0].StateName : null;
    }

    /// <summary>
    /// The state name Google returns can be spelled differently from the configured one (e.g. a renamed state). It is mapped to
    /// the vendor's configured state with the same name, or whose name starts with the other's (at least 4 letters), so the
    /// pickup rules compare the table's spelling. A name matching no configured state is returned unchanged.
    /// </summary>
    internal static string MatchConfiguredState(string placeState, IReadOnlyList<BookingEngineState> configured)
    {
        var name = Normalize(placeState);
        if (name.Length == 0 || configured.Count == 0) return placeState;

        var matches = configured
            .Where(s => !string.IsNullOrWhiteSpace(s.StateName))
            .Select(s => (State: s, Key: Normalize(s.StateName)))
            .Where(c => c.Key == name
                || (Math.Min(c.Key.Length, name.Length) >= 4 && (c.Key.StartsWith(name, StringComparison.Ordinal) || name.StartsWith(c.Key, StringComparison.Ordinal))))
            .OrderByDescending(c => c.Key == name)
            .ToList();
        return matches.Count > 0 ? matches[0].State.StateName : placeState;
    }

    private async Task<string?> GetPlaceStateAsync(string placeId, CancellationToken cancellationToken)
    {
        var key = "place-state:" + placeId;
        if (cache.TryGetValue(key, out string? cached)) return cached;

        var details = await mapsService.GetPlaceDetailsAsync(placeId, null, cancellationToken);
        var state = details is { Success: true, Data: not null } && !string.IsNullOrWhiteSpace(details.Data.StateName) ? details.Data.StateName : null;
        if (state is not null) cache.Set(key, state, PlaceStateCacheTime);
        return state;
    }

    /// <summary>Suggestions are no longer limited to the vendor's configured states: every suggestion is returned.</summary>
    public Task<IReadOnlyList<PlaceSuggestionDto>> FilterSuggestionsAsync(
        int? vendorId, IReadOnlyList<PlaceSuggestionDto> suggestions, CancellationToken cancellationToken = default) =>
        Task.FromResult(suggestions);

    // ------------------------------------------------------------------ helpers

    private static CommonResponse<T>? VendorError<T>(int? vendorId) =>
        vendorId is null
            ? ResponseFactory.Failure<T>(StatusCodes.Status400BadRequest, "VendorId is required.", "VENDOR_ID_REQUIRED")
            : vendorId <= 0 ? ResponseFactory.Failure<T>(StatusCodes.Status400BadRequest, "A valid VendorId is required.", "INVALID_VENDOR_ID") : null;

    /// <summary>Case-, accent- and spacing-insensitive form used to compare state names.</summary>
    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsWhiteSpace(c) ? ' ' : char.ToLowerInvariant(c));
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
