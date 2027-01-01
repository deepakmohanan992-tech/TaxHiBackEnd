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
    IGoogleMapsService? mapsService = null,
    IScheduleTravelService? scheduleService = null) : IAvailableCabListingService
{
    private const int MaxPageSize = 100;

    public async Task<AvailableCabListingOutcome> GetAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(request, cancellationToken);
        if (prepared.Error is not null)
            return prepared.Error;

        var listingRequest = prepared.Request ?? request;
        if (prepared.NearbyDrops is not null || prepared.Schedule is not null)
            listingRequest = listingRequest.Copy(listingRequest.CurrentPage, listingRequest.PageSize, listingRequest.VendorId,
                listingRequest.VehicleType, listingRequest.Seats, prepared.NearbyDrops, prepared.Schedule);

        var result = await searchRepository.GetAvailableCabListingAsync(listingRequest, prepared.Km, prepared.Trip, prepared.YardDistances, cancellationToken);
        AnnotateMultiCity(result.Items, prepared);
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
            var pageRequest = prepared.Request is null && page == 1 && prepared.NearbyDrops is null && prepared.Schedule is null
                ? firstPage
                : source.Copy(page, MaxPageSize, request.VendorId, request.VehicleType, request.Seats, prepared.NearbyDrops, prepared.Schedule);
            var result = await searchRepository.GetAvailableCabListingAsync(pageRequest, prepared.Km, prepared.Trip, prepared.YardDistances, cancellationToken);
            if (result.Items is { Count: > 0 } items)
                rows.AddRange(items);
            totalPages = result.TotalPages;
            page++;
        }
        while (page <= totalPages && page <= Math.Max(1, maxPages));

        AnnotateMultiCity(rows, prepared);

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

    private sealed record Prepared(decimal Km, TripContext? Trip, IReadOnlyList<YardDistance>? YardDistances, AvailableCabListingOutcome? Error = null, AvailableCabListingRequestDto? Request = null, IReadOnlyList<MultiCityLegDto>? Legs = null, IReadOnlyList<NearbyDrop>? NearbyDrops = null, ScheduleCheck? Schedule = null);

    private static Prepared Reject(string message, string errorCode) => new(0, null, null, AvailableCabListingOutcome.Fail(message, errorCode));

    private async Task<Prepared> PrepareMultiCityAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken)
    {
        // Every leg after Leg 1 starts where the previous one ended, so the journey is
        // Leg 1 pickup -> Leg 1 drop-off -> Leg 2 drop-off -> ... -> last drop-off.
        // Yard distances and the journey are measured from coordinates, so every leg needs them.
        if (request.Legs is null)
            return Reject($"A MultiCity trip needs at least {MultiCityRules.MinLegs} leg.", "MULTICITY_LEGS_REQUIRED");
        var legs = MultiCityRules.Chain(request.Legs);
        if (MultiCityRules.Validate(legs, requireCoordinates: true) is { } invalid)
            return Reject(invalid.Message, invalid.Code);

        // Vendor state restriction: every pickup, drop-off and intermediate city must be allowed before any route is computed.
        var legLocations = new List<LocationToValidate>();
        for (var i = 0; i < legs.Count; i++)
        {
            legLocations.Add(new LocationToValidate(legs[i].PickupPlaceId, legs[i].PickupLatitude, legs[i].PickupLongitude, $"Leg {i + 1} pickup ({legs[i].PickupCity})"));
            legLocations.Add(new LocationToValidate(legs[i].DropPlaceId, legs[i].DropLatitude, legs[i].DropLongitude, $"Leg {i + 1} drop-off ({legs[i].DropoffCity})"));
        }
        if (await stateService.ValidateLocationsAsync(request.VendorId, legLocations, cancellationToken) is { } notAllowed)
            return Reject(notAllowed.Message, notAllowed.Code);

        // Customer journey: the road distance of every chained leg, in order.
        decimal journeyKm = 0;
        var pricedLegs = new List<MultiCityLegDto>(legs.Count);
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var legKm = await routeDistanceService.CalculateKmBetweenAsync(leg.PickupLatitude, leg.PickupLongitude, leg.DropLatitude, leg.DropLongitude, cancellationToken);
            if (legKm is not > 0)
                return Reject($"The distance for leg {i + 1} could not be calculated.", "DISTANCE_UNAVAILABLE");
            journeyKm += legKm.Value;
            pricedLegs.Add(MultiCityRules.WithDistance(leg, legKm.Value));
        }

        // Priced with the existing Oneway rates as one journey from Leg 1 pickup to the last drop-off, billed as the full
        // yard-to-yard loop: Yard -> Leg 1 pickup + journey + last drop-off -> Yard (100% of the return, whatever the vendor's
        // ReturnTripRatePerc is). The procedure's Oneway formula with rate algorithm 200 is exactly that loop, and the yard
        // distance service measures the last drop-off -> yard distance for it.
        var journey = request.ToOnewayJourney(legs[0], legs[^1]);
        var (overnightDays, arrival) = await MultiCityDaysAsync(legs, request.PickupTime, cancellationToken);
        var trip = new TripContext(TripModes.Oneway, MultiCityRules.FullReturnRateAlgorithm)
        {
            OvernightDays = overnightDays
        };
        var yardDistances = await yardDistanceService.GetYardDistancesAsync(journey, trip, cancellationToken);
        return new Prepared(journeyKm, trip, yardDistances, Request: journey, Legs: pricedLegs,
            NearbyDrops: await NearbyDropsAsync(journey, cancellationToken),
            // The journey ends at the last drop-off when the last leg arrives.
            Schedule: await ScheduleAsync(journey, arrival, endsAtPickup: false, cancellationToken));
    }

    /// <summary>MultiCity rows carry the priced legs and the return-to-yard distance of the loop they were billed for.</summary>
    private static void AnnotateMultiCity(IEnumerable<AvailableCabListing>? rows, Prepared prepared)
    {
        if (prepared.Legs is null || rows is null)
            return;

        foreach (var row in rows)
        {
            row.TripMode = TripModes.MultiCity;
            row.Legs = [.. prepared.Legs];
            row.YardReturnKm = row.YardId is null ? null : prepared.YardDistances?.FirstOrDefault(y => y.YardId == row.YardId)?.ToDropKm;
        }
    }

    /// <summary>
    /// Only with a pickup date and time: the days from the pickup date to the final arrival by road duration (RoundTrip:
    /// the return leg's arrival). 1 (no extra charge) when the duration cannot be obtained. Arrival is that date and time,
    /// null when it cannot be worked out.
    /// </summary>
    private async Task<(int Days, DateTime? Arrival)> OvernightDaysAsync(AvailableCabListingRequestDto request, string mode, CancellationToken cancellationToken)
    {
        if (mapsService is null || mode is not (TripModes.Oneway or TripModes.Airport or TripModes.RoundTrip)
            || request.FromDate is not { } date || request.PickupTime is not { } time)
            return (1, null);

        var minutes = await RouteMinutesAsync(request.PickupLatitude, request.PickupLongitude, request.DropLatitude, request.DropLongitude, cancellationToken);
        var pickup = date.ToDateTime(time);
        if (mode != TripModes.RoundTrip)
            return (TripContext.CalendarDays(pickup, minutes), minutes is { } oneway ? pickup.AddMinutes(oneway) : null);

        if (minutes is not { } m)
            return (1, null);

        var arrival = TripContext.RoundTripArrival(pickup, request.ToDate ?? date, request.ReturnTime, m);
        return (TripContext.DaysUntil(pickup, arrival), arrival);
    }

    /// <summary>
    /// MultiCity: the last leg's arrival, with the leg times the booking gives (ReturnDateTimeResolver.ApplyMultiCityLegTimes):
    /// each leg starts at the pickup time of day on its date, or when the previous leg arrives if that is later.
    /// </summary>
    private async Task<(int Days, DateTime? Arrival)> MultiCityDaysAsync(IReadOnlyList<MultiCityLegDto> legs, TimeOnly? requestTime, CancellationToken cancellationToken)
    {
        if (mapsService is null || (legs[0].PickupTime ?? requestTime) is not { } time || legs.Any(l => l.PickupDate is null))
            return (1, null);

        DateTime? arrival = null;
        foreach (var leg in legs)
        {
            var start = leg.PickupDate!.Value.ToDateTime(time);
            if (arrival > start)
                start = arrival.Value;
            var minutes = await RouteMinutesAsync(leg.PickupLatitude, leg.PickupLongitude, leg.DropLatitude, leg.DropLongitude, cancellationToken);
            arrival = minutes is { } m ? start.AddMinutes(m) : null;
        }

        return arrival is { } last ? (TripContext.DaysUntil(legs[0].PickupDate!.Value.ToDateTime(time), last), last) : (1, null);
    }

    private async Task<int?> RouteMinutesAsync(decimal? fromLat, decimal? fromLng, decimal? toLat, decimal? toLng, CancellationToken cancellationToken)
    {
        var duration = await mapsService!.GetRouteDurationMinutesAsync(
            (double)fromLat!.Value, (double)fromLng!.Value, (double)toLat!.Value, (double)toLng!.Value, cancellationToken);
        return duration.Success && duration.Data is > 0 and <= 100000 ? duration.Data : null;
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

        // MultiCity: the legs are chained, validated and priced as one Oneway journey billed yard-to-yard (see PrepareMultiCityAsync).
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
        DateTime? arrival = null;
        if (tripMode)
        {
            var resolved = await tripContextService.ResolveAsync(request, km, cancellationToken);
            if (resolved is { Succeeded: false })
                return Reject(resolved.ErrorMessage!, resolved.ErrorCode!);

            trip = resolved!.Context!;
            (var overnightDays, arrival) = await OvernightDaysAsync(request, trip.Mode, cancellationToken);
            trip = trip with { OvernightDays = overnightDays };
            yardDistances = await yardDistanceService.GetYardDistancesAsync(request, trip, cancellationToken);
        }
        else
        {
            // Local / no mode is not priced from a yard, but a vendor's maximum pickup distance still applies.
            yardDistances = await yardDistanceService.GetPickupLimitDistancesAsync(request, cancellationToken);
        }

        return new Prepared(km, trip, yardDistances, NearbyDrops: await NearbyDropsAsync(request, cancellationToken),
            Schedule: await ScheduleAsync(request, arrival, endsAtPickup: trip?.Mode == TripModes.RoundTrip, cancellationToken));
    }

    /// <summary>
    /// The drives between this trip and each vehicle's previous / next one. Null without a pickup date and time, so a
    /// date-only search stays date based. A Local trip's end location is not known.
    /// </summary>
    private async Task<ScheduleCheck?> ScheduleAsync(AvailableCabListingRequestDto request, DateTime? arrival, bool endsAtPickup, CancellationToken cancellationToken)
    {
        if (scheduleService is null || request.FromDate is not { } date || request.PickupTime is not { } time)
            return null;

        var local = TripModes.Normalize(request.Mode) == TripModes.Local;
        return await scheduleService.CheckAsync(new ScheduleQuery
        {
            VendorId = request.VendorId,
            VehicleDetailsId = request.VehicleDetailsId is > 0 ? request.VehicleDetailsId : null,
            PickupDateTime = date.ToDateTime(time),
            EndDateTime = arrival,
            PickupPlaceId = request.PickupPlaceId,
            PickupLatitude = request.PickupLatitude,
            PickupLongitude = request.PickupLongitude,
            EndPlaceId = local ? null : endsAtPickup ? request.PickupPlaceId : request.DropPlaceId,
            EndLatitude = local ? null : endsAtPickup ? request.PickupLatitude : request.DropLatitude,
            EndLongitude = local ? null : endsAtPickup ? request.PickupLongitude : request.DropLongitude
        }, cancellationToken);
    }

    /// <summary>
    /// Vehicles coming from a drop-off at / near the pickup, each with the road km from that drop. Null when there is none,
    /// so the listing, its order and its fares are then exactly the yard-based ones.
    /// </summary>
    private async Task<IReadOnlyList<NearbyDrop>?> NearbyDropsAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken)
    {
        var drops = await searchRepository.GetNearbyDropsAsync(request, cancellationToken);
        if (drops.Count == 0)
            return null;

        foreach (var drop in drops)
        {
            // A journey matched by place id alone has no coordinates: it ended at the pickup itself.
            drop.DeadKm = drop.DropLatitude is null || drop.DropLongitude is null
                ? 0m
                : await routeDistanceService.CalculateKmBetweenAsync(
                    drop.DropLatitude, drop.DropLongitude, request.PickupLatitude, request.PickupLongitude, cancellationToken);
        }

        return drops;
    }
}
