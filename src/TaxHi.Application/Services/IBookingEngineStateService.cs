using TaxHi.Application.Models;
using TaxHi.Application.Models.Maps;

namespace TaxHi.Application.Services;

public interface IBookingEngineStateService
{
    /// <summary>The vendor's states (all, or only the active ones). Rows are maintained manually in SQL Server; this is read-only.</summary>
    Task<CommonResponse<IReadOnlyList<BookingEngineState>>> GetStatesAsync(int? vendorId, bool activeOnly, CancellationToken cancellationToken = default);

    /// <summary>Active states (names and optional bounds) of the vendor; empty when the vendor is unrestricted or vendorId is missing.</summary>
    Task<IReadOnlyList<BookingEngineState>> GetActiveStatesAsync(int? vendorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Null when every location is allowed, or the vendor has no active states (no restriction). Otherwise (message, error code)
    /// for the first location outside the vendor's states. Call before any route computation.
    /// </summary>
    Task<(string Message, string Code)?> ValidateLocationsAsync(int? vendorId, IReadOnlyList<LocationToValidate> locations, CancellationToken cancellationToken = default);

    /// <summary>
    /// State of a location: from Google Place Details when a place id is given (cached), else the single configured state of the
    /// vendor whose bounds contain the coordinates. Null when it cannot be determined.
    /// </summary>
    Task<string?> ResolveStateAsync(int? vendorId, string? placeId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken = default);

    /// <summary>Keeps only suggestions whose text names one of the vendor's active states; returns the input untouched when there are none.</summary>
    Task<IReadOnlyList<PlaceSuggestionDto>> FilterSuggestionsAsync(int? vendorId, IReadOnlyList<PlaceSuggestionDto> suggestions, CancellationToken cancellationToken = default);
}
