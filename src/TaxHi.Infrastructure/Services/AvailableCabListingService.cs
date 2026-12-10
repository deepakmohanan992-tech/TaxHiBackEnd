using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Helpers;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// The availableCabListing pipeline, moved unchanged out of SearchController so the lookup filter options can list
/// exactly the same vehicles. Every validation, message and error code is the one the endpoint has always returned.
/// </summary>
public sealed class AvailableCabListingService(
    ISearchRepository searchRepository,
    IRouteDistanceService routeDistanceService,
    IYardDistanceService yardDistanceService,
    ITripContextService tripContextService) : IAvailableCabListingService
{
    private const int MaxPageSize = 100;

    public async Task<AvailableCabListingOutcome> GetAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(request, cancellationToken);
        if (prepared.Error is not null)
            return prepared.Error;

        var result = await searchRepository.GetAvailableCabListingAsync(request, prepared.Km, prepared.Trip, prepared.YardDistances, cancellationToken);
        return new AvailableCabListingOutcome(result);
    }

    public async Task<AvailableCabListingOutcome> GetAllAsync(AvailableCabListingRequestDto request, int maxPages, CancellationToken cancellationToken = default)
    {
        var firstPage = request.Copy(1, MaxPageSize, request.VendorId, request.VehicleType, request.Seats);
        var prepared = await PrepareAsync(firstPage, cancellationToken);
        if (prepared.Error is not null)
            return prepared.Error;

        // Distance, trip context and yard distances depend only on the locations, so they are reused for every page.
        var rows = new List<AvailableCabListing>();
        var page = 1;
        int totalPages;
        do
        {
            var pageRequest = page == 1 ? firstPage : request.Copy(page, MaxPageSize, request.VendorId, request.VehicleType, request.Seats);
            var result = await searchRepository.GetAvailableCabListingAsync(pageRequest, prepared.Km, prepared.Trip, prepared.YardDistances, cancellationToken);
            if (result.Items is { Count: > 0 } items)
                rows.AddRange(items);
            totalPages = result.TotalPages;
            page++;
        }
        while (page <= totalPages && page <= Math.Max(1, maxPages));

        return new AvailableCabListingOutcome(new PagedResult<AvailableCabListing>
        {
            Items = rows,
            CurrentPage = 1,
            PageSize = rows.Count,
            TotalItems = rows.Count,
            TotalPages = rows.Count == 0 ? 0 : 1,
            Keyword = request.Keyword
        });
    }

    private sealed record Prepared(decimal Km, TripContext? Trip, IReadOnlyList<YardDistance>? YardDistances, AvailableCabListingOutcome? Error = null);

    private static Prepared Reject(string message, string errorCode) => new(0, null, null, AvailableCabListingOutcome.Fail(message, errorCode));

    private async Task<Prepared> PrepareAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken)
    {
        if (request.CurrentPage < 1)
            return Reject("CurrentPage must be greater than zero.", "INVALID_CURRENT_PAGE");

        if (request.PageSize is < 1 or > MaxPageSize)
            return Reject("PageSize must be between 1 and 100.", "INVALID_PAGE_SIZE");

        // A coordinate pair must be complete; both pairs are optional (km is then 0).
        if (request.PickupLatitude.HasValue != request.PickupLongitude.HasValue)
            return Reject("PickupLatitude and PickupLongitude must be provided together.", "INVALID_PICKUP_COORDINATES");

        if (request.DropLatitude.HasValue != request.DropLongitude.HasValue)
            return Reject("DropLatitude and DropLongitude must be provided together.", "INVALID_DROP_COORDINATES");

        // Local mode with a selected package is priced per package: the city is the pickup, and no drop is needed.
        var localPackageSearch = TripModes.Normalize(request.Mode) == TripModes.Local && request.LocalPackageId.HasValue;

        // The procedure needs a pickup and a drop, each identified by a place id or by coordinates.
        if (string.IsNullOrWhiteSpace(request.PickupPlaceId) && !request.PickupLatitude.HasValue
            || !localPackageSearch && string.IsNullOrWhiteSpace(request.DropPlaceId) && !request.DropLatitude.HasValue)
            return Reject("Pickup and drop locations are required.", "LOCATIONS_REQUIRED");

        // Trip mode (optional). No mode, or Local (reserved), keeps the existing km-based pricing untouched.
        var mode = TripModes.Normalize(request.Mode);
        if (!string.IsNullOrWhiteSpace(request.Mode) && mode is null)
            return Reject("Mode must be Oneway, RoundTrip, Airport or Local.", "INVALID_MODE");

        var tripMode = TripModes.UsesYardDistances(mode);
        // Yard distances and the customer journey are measured from coordinates; a place id alone cannot be priced.
        if (tripMode && (!request.PickupLatitude.HasValue || !request.DropLatitude.HasValue))
            return Reject("Pickup and drop coordinates are required for the selected mode.", "COORDINATES_REQUIRED");

        var km = await routeDistanceService.CalculateKmAsync(request, cancellationToken);
        if (tripMode && km <= 0)
            return Reject("The distance between pickup and drop could not be calculated.", "DISTANCE_UNAVAILABLE");

        // The rate algorithm and, for Airport mode, the terminal and direction are worked out here, not sent by the UI.
        TripContext? trip = null;
        IReadOnlyList<YardDistance>? yardDistances = null;
        if (tripMode)
        {
            var resolved = await tripContextService.ResolveAsync(request, km, cancellationToken);
            if (resolved is { Succeeded: false })
                return Reject(resolved.ErrorMessage!, resolved.ErrorCode!);

            trip = resolved!.Context!;
            yardDistances = await yardDistanceService.GetYardDistancesAsync(request, trip, cancellationToken);
        }

        return new Prepared(km, trip, yardDistances);
    }
}
