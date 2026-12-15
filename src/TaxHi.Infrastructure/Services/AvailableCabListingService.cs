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
    ITripContextService tripContextService,
    IBookingEngineStateService stateService,
    IPickupWindowService? pickupWindowService = null) : IAvailableCabListingService
{
    private const int MaxPageSize = 100;

    public async Task<AvailableCabListingOutcome> GetAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(request, cancellationToken);
        if (prepared.Error is not null)
            return prepared.Error;

        // Minimum advance booking (TaxhiBEPickupRules): only a matching rule is enforced; no rule = existing behaviour.
        // The search carries a date only, so the date is compared; the booking re-checks the exact time.
        if (pickupWindowService is not null && request.FromDate is { } fromDate && PickupQuery(request) is { } query
            && await pickupWindowService.ValidatePickupAsync(query, fromDate.ToDateTime(TimeOnly.MinValue), dateOnly: true, TimeSpan.Zero, cancellationToken) is { } tooEarly)
            return AvailableCabListingOutcome.Fail(tooEarly.Message, tooEarly.Code);

        var result = await searchRepository.GetAvailableCabListingAsync(prepared.Request ?? request, prepared.Km, prepared.Trip, prepared.YardDistances, cancellationToken);
        return new AvailableCabListingOutcome(result);
    }

    public async Task<AvailableCabListingOutcome> GetAllAsync(AvailableCabListingRequestDto request, int maxPages, CancellationToken cancellationToken = default)
    {
        var firstPage = request.Copy(1, MaxPageSize, request.VendorId, request.VehicleType, request.Seats);
        var prepared = await PrepareAsync(firstPage, cancellationToken);
        if (prepared.Error is not null)
            return prepared.Error;

        // MultiCity is priced as the Oneway journey the legs add up to; every other mode is used as sent.
        var source = prepared.Request is null ? request : prepared.Request.Copy(1, MaxPageSize, request.VendorId, request.VehicleType, request.Seats);

        // Distance, trip context and yard distances depend only on the locations, so they are reused for every page.
        var rows = new List<AvailableCabListing>();
        var page = 1;
        int totalPages;
        do
        {
            var pageRequest = prepared.Request is null && page == 1 ? firstPage : source.Copy(page, MaxPageSize, request.VendorId, request.VehicleType, request.Seats);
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

    /// <summary>The trip's pickup and other locations for the pickup rules; null when the pickup has no coordinates.</summary>
    private static PickupWindowQuery? PickupQuery(AvailableCabListingRequestDto request)
    {
        if (TripModes.Normalize(request.Mode) == TripModes.MultiCity && request.Legs is { Count: > 0 } legs)
        {
            var first = legs[0];
            if (first.PickupLatitude is null || first.PickupLongitude is null) return null;
            var stops = legs.Select((l, i) => new LocationToValidate(l.DropPlaceId, l.DropLatitude, l.DropLongitude, $"Leg {i + 1} drop-off")).ToList();
            return new PickupWindowQuery(request.VendorId, new(first.PickupPlaceId, first.PickupLatitude, first.PickupLongitude, "The pickup location"), stops);
        }

        if (request.PickupLatitude is null || request.PickupLongitude is null) return null;
        var hasDrop = !(TripModes.Normalize(request.Mode) == TripModes.Local && request.LocalPackageId.HasValue)
            && (request.DropLatitude.HasValue || !string.IsNullOrWhiteSpace(request.DropPlaceId));
        return new PickupWindowQuery(request.VendorId,
            new(request.PickupPlaceId, request.PickupLatitude, request.PickupLongitude, "The pickup location"),
            hasDrop ? [new(request.DropPlaceId, request.DropLatitude, request.DropLongitude, "The drop location")] : []);
    }

    private sealed record Prepared(decimal Km, TripContext? Trip, IReadOnlyList<YardDistance>? YardDistances, AvailableCabListingOutcome? Error = null, AvailableCabListingRequestDto? Request = null);

    private static Prepared Reject(string message, string errorCode) => new(0, null, null, AvailableCabListingOutcome.Fail(message, errorCode));

    private async Task<Prepared> PrepareMultiCityAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken)
    {
        // Yard distances and the journey are measured from coordinates, so every leg needs them.
        if (MultiCityRules.Validate(request.Legs, requireCoordinates: true) is { } invalid)
            return Reject(invalid.Message, invalid.Code);

        var legs = request.Legs!;

        // Vendor state restriction: every pickup, drop-off and intermediate city must be allowed before any route is computed.
        var legLocations = new List<LocationToValidate>();
        for (var i = 0; i < legs.Count; i++)
        {
            legLocations.Add(new LocationToValidate(legs[i].PickupPlaceId, legs[i].PickupLatitude, legs[i].PickupLongitude, $"Leg {i + 1} pickup ({legs[i].PickupCity})"));
            legLocations.Add(new LocationToValidate(legs[i].DropPlaceId, legs[i].DropLatitude, legs[i].DropLongitude, $"Leg {i + 1} drop-off ({legs[i].DropoffCity})"));
        }
        if (await stateService.ValidateLocationsAsync(request.VendorId, legLocations, cancellationToken) is { } notAllowed)
            return Reject(notAllowed.Message, notAllowed.Code);

        decimal totalKm = 0;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var legKm = await routeDistanceService.CalculateKmBetweenAsync(leg.PickupLatitude, leg.PickupLongitude, leg.DropLatitude, leg.DropLongitude, cancellationToken);
            if (legKm is not > 0)
                return Reject($"The distance for leg {i + 1} could not be calculated.", "DISTANCE_UNAVAILABLE");
            totalKm += legKm.Value;
        }

        var journey = request.ToOnewayJourney(legs[0], legs[^1]);
        var resolved = await tripContextService.ResolveAsync(journey, totalKm, cancellationToken);
        if (resolved is { Succeeded: false })
            return Reject(resolved.ErrorMessage!, resolved.ErrorCode!);

        var trip = resolved!.Context!;
        var yardDistances = await yardDistanceService.GetYardDistancesAsync(journey, trip, cancellationToken);
        return new Prepared(totalKm, trip, yardDistances, Request: journey);
    }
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

        // MultiCity: the legs are validated and priced as one Oneway journey (first pickup -> last drop, total road km of all legs).
        if (TripModes.Normalize(request.Mode) == TripModes.MultiCity)
            return await PrepareMultiCityAsync(request, cancellationToken);
        // Local mode with a selected package is priced per package: the city is the pickup, and no drop is needed.
        var localPackageSearch = TripModes.Normalize(request.Mode) == TripModes.Local && request.LocalPackageId.HasValue;

        // The procedure needs a pickup and a drop, each identified by a place id or by coordinates.
        if (string.IsNullOrWhiteSpace(request.PickupPlaceId) && !request.PickupLatitude.HasValue
            || !localPackageSearch && string.IsNullOrWhiteSpace(request.DropPlaceId) && !request.DropLatitude.HasValue)
            return Reject("Pickup and drop locations are required.", "LOCATIONS_REQUIRED");

        // Trip mode (optional). No mode, or Local (reserved), keeps the existing km-based pricing untouched.
        var mode = TripModes.Normalize(request.Mode);
        if (!string.IsNullOrWhiteSpace(request.Mode) && mode is null)
            return Reject("Mode must be Oneway, RoundTrip, Airport, Local or MultiCity.", "INVALID_MODE");

        // Vendor state restriction (no-op for a vendor with no configured states): validated before the route is computed.
        var locations = new List<LocationToValidate>
        {
            new(request.PickupPlaceId, request.PickupLatitude, request.PickupLongitude, "The pickup location")
        };
        if (!localPackageSearch)
            locations.Add(new(request.DropPlaceId, request.DropLatitude, request.DropLongitude, "The drop location"));
        if (await stateService.ValidateLocationsAsync(request.VendorId, locations, cancellationToken) is { } notAllowed)
            return Reject(notAllowed.Message, notAllowed.Code);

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
