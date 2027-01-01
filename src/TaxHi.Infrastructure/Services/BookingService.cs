using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using TaxHi.Application.Enums;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Helpers;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Application.Models.Authentication;

namespace TaxHi.Infrastructure.Services;

public sealed partial class BookingService(
    IBookingRepository repository,
    IBookingInvoiceService invoiceService,
    IBookingRouteRepository routeRepository,
    IAuthenticationRepository authenticationRepository,
    IOtpNotifier otpNotifier,
    IOptions<AuthenticationOptions> authenticationOptions,
    IBookingConfirmationEmailService emailService,
    IConfiguration configuration,
    ILogger<BookingService> logger,
    IBookingPackageRepository? packageRepository = null,
    IBookingLegRepository? legRepository = null,
    IBookingEngineStateService? stateService = null,
    IGoogleMapsService? mapsService = null,
    IEmailOtpSender? emailOtpSender = null,
    IEmailUserRepository? emailUsers = null,
    IPickupLimitService? pickupLimitService = null) : IBookingService
{
    private const decimal PartPayPercent = 50m;
    private const decimal Tolerance = 0.01m;
    /// <summary>Upper bound of any stored distance (DECIMAL(10,2) columns; far beyond any real trip).</summary>
    private const decimal MaxKm = 99999m;

    /// <summary>The MultiCity details stored with a booking: the chained legs and the km the selected vehicle was priced on.</summary>
    internal static MultiCityBookingDto MultiCitySummary(SaveBookingPaymentRequest r, List<MultiCityLegDto> chainedLegs) => new()
    {
        LegCount = chainedLegs.Count,
        TotalCalculatedKm = r.TotalCalculatedKm,
        CustomerJourneyKm = r.CustomerJourneyKm,
        YardId = r.YardId,
        YardToPickupKm = r.YardToPickupKm,
        YardReturnKm = r.YardReturnKm,
        Legs = chainedLegs
    };

    [GeneratedRegex(@"^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z]{1}[1-9A-Z]{1}Z[0-9A-Z]{1}$")]
    private static partial Regex GstinPattern();

    /// <summary>
    /// MultiCity only (every other trip type is untouched): the booking's pickup / drop-off default to Leg 1's pickup city and
    /// the last leg's drop-off city when the client left them blank, and the route label ends with "(Multi City)" instead of
    /// "(Oneway)" (MultiCity is priced as a Oneway journey).
    /// </summary>
    internal static void NormalizeMultiCity(SaveBookingPaymentRequest r)
    {
        if (TripModes.Normalize(r.TripType) != TripModes.MultiCity || r.Legs is not { Count: > 0 } legs || legs.Any(l => l is null))
            return;

        var chained = MultiCityRules.Chain(legs);
        var first = chained[0].PickupCity?.Trim();
        var last = chained[^1].DropoffCity?.Trim();

        if (string.IsNullOrWhiteSpace(r.PickupLocation) && !string.IsNullOrEmpty(first))
            r.PickupLocation = first;
        if (string.IsNullOrWhiteSpace(r.DropLocation) && !string.IsNullOrEmpty(last))
            r.DropLocation = last;

        ClearPlaceholderLegTimes(r, chained);

        // Every leg becomes one VehicleBookingDetails row. Built from the legs when the client did not send them.
        r.MultiCityLegs ??= chained.Select((leg, i) => new MultiCityBookingLegDto
        {
            OrderNo = i + 1,
            PickUpCity = leg.PickupCity?.Trim(),
            DropCity = leg.DropoffCity?.Trim(),
            JourneyDate = leg.PickupDate,
            StartingTime = i == 0 ? leg.PickupTime?.ToString("HH:mm") : null
        }).ToList();

        // The booking row spans the whole trip (availability and date-range checks): up to the last leg's date.
        if (r.MultiCityLegs.Where(l => l?.JourneyDate is not null).Select(l => l.JourneyDate!.Value).DefaultIfEmpty().Max() is { } lastDate
            && lastDate != default)
        {
            if (r.DropDate is null || r.DropDate < lastDate)
                r.DropDate = lastDate;
            if (r.ReturnDateTime is null || DateOnly.FromDateTime(r.ReturnDateTime.Value) < lastDate)
            {
                var lastLeg = r.MultiCityLegs.Last(l => l?.JourneyDate == lastDate);
                var time = TimeOnly.TryParseExact(lastLeg.EndingTime, "HH:mm", out var end) ? end : TimeOnly.FromDateTime(r.PickupDateTime);
                r.ReturnDateTime = lastDate.ToDateTime(time);
            }
        }

        const string label = "(Multi City)";
        if (string.IsNullOrWhiteSpace(r.Route))
        {
            if (!string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(last))
                r.Route = $"{first} - {last} {label}";
        }
        else if (r.Route.TrimEnd().EndsWith("(Oneway)", StringComparison.OrdinalIgnoreCase))
        {
            r.Route = r.Route.TrimEnd()[..^"(Oneway)".Length].TrimEnd() + " " + label;
        }
    }

    /// <summary>
    /// Null when the RoundTrip dates are valid. The return time must not precede the pickup, DropDate (when sent) must be the
    /// return date, and the trip is limited to <see cref="RoundTripDays.MaxDays"/> day rows (one VehicleBookingDetails row per day).
    /// </summary>
    internal static (string Message, string Code)? ValidateRoundTrip(SaveBookingPaymentRequest r)
    {
        var pickup = RoundTripDays.ToLocalWallClock(r.PickupDateTime);
        if (r.ReturnDateTime is { } ret)
        {
            var local = RoundTripDays.ToLocalWallClock(ret);
            if (local < pickup)
                return ("ReturnDateTime cannot be before PickupDateTime.", "INVALID_RETURN_DATETIME");
            if (r.DropDate is { } drop && drop != DateOnly.FromDateTime(local))
                return ("DropDate must be the date of ReturnDateTime for a round trip.", "INVALID_DROP_DATE");
        }
        if (r.DropTime is { } dropTime)
        {
            var returnDate = r.DropDate
                ?? DateOnly.FromDateTime(r.ReturnDateTime is { } sent ? RoundTripDays.ToLocalWallClock(sent) : pickup);
            if (returnDate.ToDateTime(dropTime) < pickup)
                return ("DropTime cannot be before the pickup time when returning on the pickup date.", "INVALID_DROP_TIME");
        }
        if (RoundTripDays.Count(r.PickupDateTime, r.DropDate, r.ReturnDateTime) > RoundTripDays.MaxDays)
            return ($"A round trip can span at most {RoundTripDays.MaxDays} days.", "ROUNDTRIP_TOO_LONG");
        return null;
    }

    /// <summary>Null when the MultiCity booking legs (the VehicleBookingDetails rows) are valid, otherwise (message, error code).</summary>
    internal static (string Message, string Code)? ValidateMultiCityBookingLegs(SaveBookingPaymentRequest r)
    {
        if (r.MultiCityLegs is not { Count: > 0 } legs)
            return ("A MultiCity booking needs at least 1 leg in MultiCityLegs.", "MULTICITY_LEGS_REQUIRED");
        if (legs.Count > MultiCityRules.MaxLegs)
            return ($"A MultiCity trip can have at most {MultiCityRules.MaxLegs} legs.", "MULTICITY_TOO_MANY_LEGS");

        DateOnly? previous = null;
        for (var i = 0; i < legs.Count; i++)
        {
            var leg = legs[i];
            var n = i + 1;
            if (leg is null || string.IsNullOrWhiteSpace(leg.PickUpCity) || string.IsNullOrWhiteSpace(leg.DropCity))
                return ($"Leg {n}: pickup and drop-off cities are required.", "MULTICITY_LEG_LOCATION_REQUIRED");
            if (leg.PickUpCityId is <= 0 || leg.DropCityId is <= 0)
                return ($"Leg {n}: city ids must be positive.", "MULTICITY_LEG_INVALID_CITY");
            if (leg.JourneyDate is not { } date)
                return ($"Leg {n}: journey date is required.", "MULTICITY_LEG_DATE_REQUIRED");
            if (previous is { } before && date < before)
                return ($"Leg {n}: journey date cannot be before the previous leg.", "MULTICITY_LEG_DATE_ORDER");
            if ((!string.IsNullOrWhiteSpace(leg.StartingTime) && !TimeOnly.TryParseExact(leg.StartingTime, "HH:mm", out _))
                || (!string.IsNullOrWhiteSpace(leg.EndingTime) && !TimeOnly.TryParseExact(leg.EndingTime, "HH:mm", out _)))
                return ($"Leg {n}: times must be in HH:mm (24-hour) format.", "MULTICITY_LEG_INVALID_TIME");
            previous = date;
        }

        if (legs[0].JourneyDate != DateOnly.FromDateTime(r.PickupDateTime))
            return ("PickupDateTime must be on the journey date of leg 1.", "MULTICITY_LEG_DATE_MISMATCH");
        if (r.DropDate is { } drop && drop < legs[^1].JourneyDate)
            return ("DropDate must cover the last leg's journey date.", "INVALID_DROP_DATE");
        return null;
    }

    /// <summary>
    /// The website sends each MultiCity leg with EndingTime = StartingTime (the pickup time) because it does not know the arrival. A leg
    /// cannot take no time, so such an EndingTime is dropped and worked out from the route; a later leg's StartingTime is dropped too
    /// unless the customer chose a time for that leg.
    /// </summary>
    private static void ClearPlaceholderLegTimes(SaveBookingPaymentRequest r, List<MultiCityLegDto> chained)
    {
        if (r.MultiCityLegs is not { Count: > 0 } rows || rows.Any(l => l is null))
            return;

        var ordered = rows.Select((row, i) => (Row: row, Order: row.OrderNo ?? i + 1)).OrderBy(x => x.Order).Select(x => x.Row).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var row = ordered[i];
            if (string.IsNullOrWhiteSpace(row.EndingTime) || row.EndingTime != row.StartingTime)
                continue;

            row.EndingTime = null;
            if (i > 0 && (i >= chained.Count || chained[i].PickupTime is null))
                row.StartingTime = null;
        }
    }

    /// <summary>
    /// Driving minutes of the leg that decides @ReturnDateTime (see <see cref="ReturnDateTimeResolver"/>): Oneway / Airport / Local pickup -> drop,
    /// RoundTrip the return leg drop -> pickup, MultiCity the last leg. The client's RouteDetails duration is used when it has one (the
    /// availableCabListing route carries none, so it is saved as 0); otherwise Google is asked. Null when unknown: the resolver then falls
    /// back as before, and a Google failure never fails the booking. A Local trip with a package needs no route at all.
    /// </summary>
    internal async Task<int?> ResolveReturnRouteMinutesAsync(SaveBookingPaymentRequest r, decimal? packageHours, CancellationToken cancellationToken)
    {
        var mode = TripModes.Normalize(r.TripType);
        if (mode == TripModes.Local && packageHours is > 0)
            return null;

        double? fromLat = null, fromLng = null, toLat = null, toLng = null;
        if (mode == TripModes.MultiCity)
        {
            if (r.Legs is not { Count: > 0 } legs || legs.Any(l => l is null))
                return null;
            var last = MultiCityRules.Chain(legs)[^1];
            (fromLat, fromLng, toLat, toLng) = ((double?)last.PickupLatitude, (double?)last.PickupLongitude, (double?)last.DropLatitude, (double?)last.DropLongitude);
        }
        else if (r.RouteDetails is { } route)
        {
            if (route.GoogleDurationMinutes > 0)
                return route.GoogleDurationMinutes;
            // The return leg runs from the TO location back to the pick-up.
            (fromLat, fromLng, toLat, toLng) = mode == TripModes.RoundTrip
                ? (route.DropLatitude, route.DropLongitude, route.PickupLatitude, route.PickupLongitude)
                : (route.PickupLatitude, route.PickupLongitude, route.DropLatitude, route.DropLongitude);
        }

        var minutes = await LookUpRouteMinutesAsync(fromLat, fromLng, toLat, toLng, cancellationToken);
        // Stored with the booking's route details too (they were saved as 0 when the client had no duration).
        if (minutes is { } found && mode != TripModes.MultiCity && r.RouteDetails is { GoogleDurationMinutes: 0 } details)
            details.GoogleDurationMinutes = found;
        return minutes;
    }

    /// <summary>MultiCity only: driving minutes of every chained leg, in order; <paramref name="lastLegMinutes"/> is already known.</summary>
    private async Task<List<int?>> ResolveMultiCityLegMinutesAsync(SaveBookingPaymentRequest r, int? lastLegMinutes, CancellationToken cancellationToken)
    {
        var minutes = new List<int?>();
        if (r.Legs is not { Count: > 0 } legs || legs.Any(l => l is null))
            return minutes;

        foreach (var leg in MultiCityRules.Chain(legs).SkipLast(1))
            minutes.Add(await LookUpRouteMinutesAsync((double?)leg.PickupLatitude, (double?)leg.PickupLongitude,
                (double?)leg.DropLatitude, (double?)leg.DropLongitude, cancellationToken));
        minutes.Add(lastLegMinutes);
        return minutes;
    }

    /// <summary>Google's driving minutes between two points; null when unknown. Never fails the booking.</summary>
    private async Task<int?> LookUpRouteMinutesAsync(double? fromLat, double? fromLng, double? toLat, double? toLng, CancellationToken cancellationToken)
    {
        if (mapsService is null || fromLat is null || fromLng is null || toLat is null || toLng is null
            || (fromLat == 0 && fromLng == 0) || (toLat == 0 && toLng == 0))
            return null;

        try
        {
            var response = await mapsService.GetRouteDurationMinutesAsync(fromLat.Value, fromLng.Value, toLat.Value, toLng.Value, cancellationToken);
            return response.Success && response.Data > 0 ? response.Data : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not look up the route duration for the return time; falling back to the pickup time.");
            return null;
        }
    }

    public async Task<CommonResponse<SaveBookingPaymentResponse>> SaveBookingPaymentAsync(
        SaveBookingPaymentRequest request, int userId,
        CancellationToken cancellationToken = default)
    {
        NormalizeMultiCity(request);
        if (TripModes.Normalize(request.TripType) != TripModes.RoundTrip)
            request.DropTime = null;

        var error = Validate(request, BookingSettings.RazorpayPlatformPercentage(configuration), out var amounts);
        if (error is not null)
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, error.Value.Message, error.Value.Code);

        // Vendor state restriction (no-op for a vendor with no configured states): the same check the search ran, repeated here
        // so a booking cannot be saved for a location the vendor does not serve.
        var locations = BookingLocations(request);
        if (stateService is not null && locations.Count > 0
            && await stateService.ValidateLocationsAsync(request.VendorId, locations, cancellationToken) is { } notAllowed)
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, notAllowed.Message, notAllowed.Code);

        try
        {
            // Vendor maximum pickup distance (no-op for a vendor without one): the search applied it, but the pickup can be
            // changed afterwards, so the booked vehicle is checked again against the pickup actually being booked.
            if (pickupLimitService is not null)
            {
                var (latitude, longitude) = BookingPickup(request);
                var (dropLatitude, dropLongitude) = BookingDrop(request);
                if (await pickupLimitService.ValidateAsync(request.VehicleDetailsId, latitude, longitude, cancellationToken, dropLatitude, dropLongitude, request.PickupDateTime) is { } tooFar)
                    return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, tooFar.Message, tooFar.Code);
            }

            // Optional package: only a request that selected a package for an Oneway / RoundTrip / Local trip is looked at.
            // When no package applies (or the lookup is unavailable) the booking goes through the existing logic untouched.
            var packageError = LocalPackageRules.ValidateRequest(request);
            if (packageError is not null)
                return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, packageError.Value.Message, packageError.Value.Code);

            BookingPackageDto? package = null;
            if (packageRepository is not null && LocalPackageRules.IsPackageRequest(request))
            {
                LocalPackageRate? rate = null;
                var lookedUp = true;
                try
                {
                    rate = await packageRepository.GetLocalPackageRateAsync(request.VendorId, request.VehicleCategoryId, request.LocalPackageId!.Value, cancellationToken);
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lookedUp = false;
                    logger.LogError(ex, "Package lookup failed (SQL error {Number}); booking continues without a package.", ex.Number);
                }

                if (lookedUp)
                {
                    var validated = LocalPackageRules.ValidateAgainst(request, rate);
                    if (validated.Error is { } invalid)
                        return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, invalid.Message, invalid.Code);
                    package = validated.Package;
                }
            }

            var routeMinutes = await ResolveReturnRouteMinutesAsync(request, package?.PackageHours, cancellationToken);
            ReturnDateTimeResolver.Apply(request, package?.PackageHours, routeMinutes);
            request.ReturnRouteMinutes = routeMinutes;
            if (TripModes.Normalize(request.TripType) == TripModes.MultiCity)
                ReturnDateTimeResolver.ApplyMultiCityLegTimes(request,
                    await ResolveMultiCityLegMinutesAsync(request, routeMinutes, cancellationToken));

            var saved = await repository.SaveBookingPaymentAsync(request, userId, amounts!, BookingRepository.GenerateBookingNo(), BookingRepository.GetTripCode(), cancellationToken);

            // Stored once the booking exists (idempotent, so a duplicate request is harmless). The booking is already committed,
            // so a failure here is logged, not returned; the response still carries the validated package.
            if (package is not null && packageRepository is not null)
            {
                saved.Package = package;
                try
                {
                    await packageRepository.SaveBookingPackageAsync(saved.BookingId, package, cancellationToken);
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not save the package of booking {BookingId} (SQL error {Number}).", saved.BookingId, ex.Number);
                }
            }

            // The booking is committed at this point. Invoice generation is best-effort and never throws,
            // so a PDF problem cannot turn a saved booking into a failed response.
            var invoice = await invoiceService.EnsureInvoiceAsync(saved.BookingId, userId, saved.BookingNo, cancellationToken: cancellationToken);
            saved.InvoiceGenerated = invoice.InvoiceGenerated;
            saved.InvoiceUrl = invoice.InvoiceUrl;

            // Optional Google route details; best-effort for the same reason as the invoice.
            if (request.RouteDetails is not null && !saved.IsDuplicateRequest)
            {
                try
                {
                    await routeRepository.SaveRouteDetailsAsync(saved.BookingId, request.RouteDetails, cancellationToken);
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not save route details for booking {BookingId} (SQL error {Number}).", saved.BookingId, ex.Number);
                }
            }

            // MultiCity legs, total km and yard; best-effort for the same reason as the route details (the booking is already committed).
            if (TripModes.Normalize(request.TripType) == TripModes.MultiCity && request.Legs is { Count: > 0 } legs)
            {
                var multiCity = MultiCitySummary(request, MultiCityRules.Chain(legs));
                saved.MultiCity = multiCity;
                try
                {
                    if (legRepository is not null && !saved.IsDuplicateRequest)
                        await legRepository.SaveLegsAsync(saved.BookingId, multiCity.Legs, multiCity, cancellationToken);
                }
                catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Could not save the legs of booking {BookingId} (SQL error {Number}).", saved.BookingId, ex.Number);
                }
            }
            return ResponseFactory.Success(saved, saved.IsDuplicateRequest
                ? "This booking request was already processed. Returning the existing booking."
                : "Booking saved successfully. Payment is pending.");
        }
        // The procedure re-raises its errors as 50000 but keeps the state: 54 = already reserved, 53 = marked unavailable by the vendor.
        catch (SqlException ex) when (ex.Number == 50003 || ex is { Number: 50000, State: 54 })
        {
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest,
                "This vehicle has already been reserved for the selected date and time. Please select another vehicle or date.",
                "VEHICLE_ALREADY_RESERVED");
        }
        catch (SqlException ex) when (ex is { Number: 50000, State: 53 })
        {
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest,
                "This vehicle is not available for the selected dates. Please select another vehicle or date.",
                "VEHICLE_UNAVAILABLE");
        }
        // Vehicle lock timeout / deadlock victim (state 52 once re-raised by the procedure).
        catch (SqlException ex) when (ex.Number is 50002 or 1205 || ex is { Number: 50000, State: 52 })
        {
            logger.LogWarning(ex, "Vehicle booking lock contention (SQL error {Number}).", ex.Number);
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status409Conflict,
                "The vehicle is being booked by another customer right now. Please try again in a moment.",
                "BOOKING_LOCK_TIMEOUT");
        }
        catch (SqlException ex) when (ex.Number is 50004 or 50006)
        {
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, ex.Message, "INVALID_BOOKING_DATA");
        }
        catch (SqlException ex) when (ex.Number is 547) // FK / CHECK violation
        {
            logger.LogWarning(ex, "Constraint violation while saving booking.");
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status400BadRequest, "The booking data violates a database constraint.", "BOOKING_CONSTRAINT_VIOLATION");
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Database error while saving booking (SQL error {Number}).", ex.Number);
            return ResponseFactory.Failure<SaveBookingPaymentResponse>(StatusCodes.Status500InternalServerError, "Unable to save the booking right now. Please try again.", "BOOKING_SAVE_FAILED");
        }
    }

    private static readonly string[] BookingModes = ["Upcoming", "Current", "History"];

    public async Task<CommonResponse<BookingListResponseDto>> GetBookingsAsync(
        int userId,
        int? vendorId,
        string? mode,
        int currentPage,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
            return ResponseFactory.Failure<BookingListResponseDto>(StatusCodes.Status401Unauthorized, "Authentication is required.", "UNAUTHORIZED");

        var normalizedMode = BookingModes.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (normalizedMode is null)
            return ResponseFactory.Failure<BookingListResponseDto>(StatusCodes.Status400BadRequest, "Mode must be Upcoming, Current or History.", "INVALID_MODE");
        if (currentPage < 1)
            return ResponseFactory.Failure<BookingListResponseDto>(StatusCodes.Status400BadRequest, "CurrentPage must be greater than zero.", "INVALID_CURRENT_PAGE");
        if (pageSize is < 1 or > 100)
            return ResponseFactory.Failure<BookingListResponseDto>(StatusCodes.Status400BadRequest, "PageSize must be between 1 and 100.", "INVALID_PAGE_SIZE");

        try
        {
            var bookings = await repository.GetBookingsAsync(userId, vendorId, normalizedMode, currentPage, pageSize, cancellationToken);

            // Package of each booking that has one (read separately, so the booking list procedure is untouched).
            var packages = await BookingPackageLookup.TryGetAsync(packageRepository, bookings.Items.Select(b => b.BookingId).ToList(), logger, cancellationToken);
            foreach (var booking in bookings.Items)
                if (packages.TryGetValue(booking.BookingId, out var bookingPackage))
                    booking.Package = bookingPackage;

            // MultiCity legs and km of the MultiCity bookings only (read separately, so the booking list procedure is untouched).
            var multiCityIds = bookings.Items
                .Where(b => TripModes.Normalize(b.TripType) == TripModes.MultiCity)
                .Select(b => b.BookingId)
                .ToList();
            var multiCity = await BookingLegLookup.TryGetAsync(legRepository, multiCityIds, logger, cancellationToken);
            foreach (var booking in bookings.Items)
                if (multiCity.TryGetValue(booking.BookingId, out var bookingLegs))
                    booking.MultiCity = bookingLegs;

            return ResponseFactory.Success(bookings, bookings.TotalRecords == 0
                ? $"No {normalizedMode.ToLowerInvariant()} bookings found."
                : $"{normalizedMode} bookings retrieved successfully.");
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Database error while fetching bookings (SQL error {Number}).", ex.Number);
            return ResponseFactory.Failure<BookingListResponseDto>(StatusCodes.Status500InternalServerError, "Unable to fetch bookings right now. Please try again.", "BOOKINGS_FETCH_FAILED");
        }
    }

    public async Task<CommonResponse<VendorConfigurationResponse>> GetVendorConfigurationAsync(
        int? vendorId, int? vehicleBrandId, CancellationToken cancellationToken = default)
    {
        if (vendorId is null or <= 0)
            return ResponseFactory.Failure<VendorConfigurationResponse>(StatusCodes.Status400BadRequest, "A valid VendorId is required.", "INVALID_VENDOR_ID");
        if (vehicleBrandId is <= 0)
            return ResponseFactory.Failure<VendorConfigurationResponse>(StatusCodes.Status400BadRequest, "VehicleBrandId must be greater than zero.", "INVALID_VEHICLE_BRAND_ID");

        try
        {
            var (config, items) = await repository.GetVendorConfigurationAsync(vendorId, vehicleBrandId, cancellationToken);

            static List<string> Texts(IEnumerable<VendorItem> rows, int type) =>
                rows.Where(r => r.ItemType == type && !string.IsNullOrWhiteSpace(r.ItemText))
                    .Select(r => r.ItemText.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            var data = new VendorConfigurationResponse
            {
                ReturnTripRatePerc = config?.ReturnTripRatePerc ?? 0,
                IsPartialPaymentAllowed = config?.IsPartialPaymentAllowed ?? false,
                PartialPaymentPerc = config?.PartialPaymentPerc ?? 0,
                Inclusions = Texts(items, 1),
                Exclusions = Texts(items, 2)
            };
            return ResponseFactory.Success(data, "Vendor configuration retrieved successfully.");
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Database error while fetching vendor configuration (SQL error {Number}).", ex.Number);
            return ResponseFactory.Failure<VendorConfigurationResponse>(StatusCodes.Status500InternalServerError, "Unable to fetch vendor configuration right now. Please try again.", "VENDOR_CONFIGURATION_FETCH_FAILED");
        }
    }

    // ------------------------------------------------------------------ cancellation

    private const string RefundPending = "Pending";

    private static string CancellationOtpPurpose(long bookingId) => $"BookingCancellation:{bookingId}";

    public async Task<CommonResponse<object>> SendCancellationOtpAsync(
        SendCancellationOtpRequest request, int userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
            return ResponseFactory.Failure<object>(StatusCodes.Status401Unauthorized, "Authentication is required.", "UNAUTHORIZED");
        if (request is null || request.BookingId is <= 0 or > int.MaxValue)
            return ResponseFactory.Failure<object>(StatusCodes.Status400BadRequest, "A valid BookingId is required.", "INVALID_BOOKING_ID");

        try
        {
            var context = await repository.GetCancellationContextAsync(request.BookingId, userId, cancellationToken);
            if (context is null)
                return ResponseFactory.Failure<object>(StatusCodes.Status404NotFound, "Booking not found.", "BOOKING_NOT_FOUND");
            var statusError = CancellableError(context);
            if (statusError is not null)
                return ResponseFactory.Failure<object>(statusError.StatusCode, statusError.Message, statusError.ErrorCode ?? "BOOKING_NOT_CANCELLABLE");

            // The OTP goes to the account holder's own mobile number (or, for an email-only account, its email),
            // never to a number typed into the booking.
            var user = await authenticationRepository.GetUserByIdAsync(userId, cancellationToken);
            var emailOnly = emailUsers is not null && await emailUsers.IsEmailOnlyAsync(userId, cancellationToken);
            var email = emailOnly ? (await authenticationRepository.GetAuthUserDetailsAsync(userId, null, cancellationToken))?.Email : null;
            if (emailOnly && (string.IsNullOrWhiteSpace(email) || emailOtpSender is null))
                return ResponseFactory.Failure<object>(StatusCodes.Status409Conflict, "No email address is registered for this account.", "EMAIL_NOT_AVAILABLE");
            if (user is null || (!emailOnly && !MobileNumberHelper.IsValidMobile(user.MobileNumber)))
                return ResponseFactory.Failure<object>(StatusCodes.Status409Conflict, "No valid mobile number is registered for this account.", "MOBILE_NOT_AVAILABLE");

            var settings = authenticationOptions.Value;
            var mobile = MobileNumberHelper.NormalizeMobile(user.MobileNumber);
            var purpose = CancellationOtpPurpose(context.BookingId);
            var otp = OtpService.CreateNumericCode(6);
            var created = await authenticationRepository.CreateOtpAsync(mobile, purpose, TokenHelper.Hash(otp, settings.JwtSigningKey),
                DateTime.Now.AddMinutes(settings.OtpExpiryMinutes), settings.OtpMaxAttempts, settings.OtpResendCooldownSeconds, cancellationToken);
            if (!created.Accepted)
                return ResponseFactory.Failure<object>(StatusCodes.Status429TooManyRequests, "OTP resend is temporarily unavailable.", "OTP_RATE_LIMITED", created.RetryAfterSeconds);

            var sent = emailOnly
                ? await emailOtpSender!.SendAsync(email!, purpose, otp, cancellationToken)
                : await otpNotifier.SendAsync(mobile, purpose, otp, cancellationToken);
            if (!sent)
                return ResponseFactory.Failure<object>(StatusCodes.Status502BadGateway, "We could not send the OTP right now. Please try again shortly.", "OTP_SEND_FAILED", settings.OtpResendCooldownSeconds);
            return ResponseFactory.Success<object>(new { created.Expires, MaskedMobile = emailOnly ? EmailOnlyAccount.MaskEmail(email!) : MobileNumberHelper.MaskMobile(mobile) }, "Cancellation OTP sent successfully.");
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Database error while sending the cancellation OTP for booking {BookingId} (SQL error {Number}).", request.BookingId, ex.Number);
            return ResponseFactory.Failure<object>(StatusCodes.Status500InternalServerError, "Unable to send the OTP right now. Please try again.", "OTP_SEND_FAILED");
        }
    }

    public async Task<CommonResponse<CancelBookingResponse>> CancelBookingAsync(
        CancelBookingRequest request, int userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status401Unauthorized, "Authentication is required.", "UNAUTHORIZED");
        if (request is null || request.BookingId is <= 0 or > int.MaxValue)
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "A valid BookingId is required.", "INVALID_BOOKING_ID");
        if (request.BookingId is > int.MaxValue or < 0)
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "BookingId is not valid.", "INVALID_TRIP_ID");

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 200)
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "A cancellation reason is required (max 200 characters).", "INVALID_REASON");
        if (string.Equals(reason, "Other", StringComparison.OrdinalIgnoreCase))
        {
            // "Other" needs the customer's own text, which is what gets stored as the reason.
            var other = request.Remarks?.Trim();
            if (string.IsNullOrEmpty(other))
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "Please describe the reason when selecting Other.", "OTHER_REASON_REQUIRED");
            reason = other.Length > 190 ? other[..190] : other;
            reason = "Other: " + reason;
        }
        var remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
        if (remarks is { Length: > 500 })
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "Remarks can be at most 500 characters.", "INVALID_REMARKS");
        var otp = request.Otp?.Trim() ?? string.Empty;
        if (otp.Length != 6 || !otp.All(char.IsDigit))
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "A valid 6-digit OTP is required to cancel a booking.", "OTP_REQUIRED");
        long? bookingId = request.BookingId is > 0 ? request.BookingId : null; // 0 means "not supplied"

        BookingCancellationContext? context;
        BookingCancellationResult result;
        try
        {
            context = await repository.GetCancellationContextAsync(request.BookingId, userId, cancellationToken);
            // Same answer for "not yours" and "missing" so booking ids cannot be probed.
            if (context is null)
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status404NotFound, "Booking not found.", "BOOKING_NOT_FOUND");
            if (bookingId is not null && context.BookingId != bookingId)
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "The trip does not belong to this booking.", "TRIP_MISMATCH");

            var statusError = CancellableError(context);
            if (statusError is not null)
                return statusError;

            // OTP is checked last, after the cheap rejections, so a wrong booking never burns an attempt. It is mandatory.
            var user = await authenticationRepository.GetUserByIdAsync(userId, cancellationToken);
            if (user is null || (!MobileNumberHelper.IsValidMobile(user.MobileNumber)
                && !(emailUsers is not null && await emailUsers.IsEmailOnlyAsync(userId, cancellationToken))))
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status409Conflict, "No valid mobile number is registered for this account.", "MOBILE_NOT_AVAILABLE");
            var verification = await authenticationRepository.VerifyOtpAsync(
                MobileNumberHelper.NormalizeMobile(user.MobileNumber), CancellationOtpPurpose(context.BookingId),
                TokenHelper.Hash(otp, authenticationOptions.Value.JwtSigningKey), cancellationToken);
            if (!verification.Success)
                return ResponseFactory.Failure<CancelBookingResponse>(
                    verification.FailureCode == "OTP_MAX_ATTEMPTS" ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized,
                    verification.FailureCode switch
                    {
                        "OTP_EXPIRED" => "OTP expired. Please request a new one.",
                        "OTP_MAX_ATTEMPTS" => "Too many invalid attempts. Please request a new OTP.",
                        "OTP_NOT_FOUND" => "No active OTP found. Please request a new one.",
                        _ => "Invalid OTP"
                    },
                    string.IsNullOrEmpty(verification.FailureCode) ? "OTP_INVALID" : verification.FailureCode);

            var refund = CalculateRefund(context, DateTime.Now);
            result = await repository.CancelBookingAsync(context.BookingId, userId, 0, reason, remarks, refund, cancellationToken);
        }
        catch (SqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Database error while cancelling booking {BookingId} (SQL error {Number}).", request.BookingId, ex.Number);
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status500InternalServerError, "Unable to cancel the booking right now. Please try again.", "BOOKING_CANCEL_FAILED");
        }

        // The stored procedure re-checks under a lock, so a concurrent cancel/payment can still lose the race here.
        switch (result.Outcome)
        {
            case "Cancelled":
                break;
            case "NotFound":
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status404NotFound, "Booking not found.", "BOOKING_NOT_FOUND");
            case "TripMismatch":
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status400BadRequest, "The trip does not belong to this booking.", "TRIP_MISMATCH");
            default:
                return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status409Conflict,
                    $"This booking is {(result.PreviousStatus ?? "no longer active").ToLowerInvariant()} and cannot be cancelled.", "BOOKING_NOT_CANCELLABLE");
        }

        // From here the cancellation is committed. Nothing below may fail it, and a client disconnect must not
        // skip the refund, so none of it observes the request's cancellation token.
        var cancelledDate = DateTime.SpecifyKind(result.CancelledDateUtc ?? DateTime.UtcNow, DateTimeKind.Utc).ToLocalTime();
        // Refunds are paid manually by the accounts team; the cancellation email tells them what is due.
        var refundStatus = result.RefundStatus;

        try
        {
            await emailService.SendBookingCancellationAsync(context.BookingId, userId,
                new BookingCancellationEmailInfo(reason, remarks, cancelledDate, result.RefundAmount, refundStatus,
                    context.AmountPaid, context.PaymentGatewayPaymentId));
        }
        catch (Exception ex)
        {
            // The email service already swallows its own failures; this guards against anything else (e.g. DI/config).
            logger.LogError(ex, "Cancellation email failed for booking {BookingId}.", context.BookingId);
        }

        return ResponseFactory.Success(new CancelBookingResponse
        {
            BookingId = context.BookingId,
            BookingNo = context.BookingNo,
            BookingStatus = "Cancelled",
            CancelledDate = cancelledDate,
            RefundAmount = result.RefundAmount,
            RefundStatus = refundStatus,
            RefundMessage = refundStatus switch
            {
                RefundPending => "Your refund has been recorded. Our accounts team will process it manually.",
                _ => "No refund applies to this cancellation."
            }
        }, "Booking cancelled successfully.");
    }

    private static CommonResponse<CancelBookingResponse>? CancellableError(BookingCancellationContext c)
    {
        if (c.BookingStatus is not ("Pending" or "Confirmed"))
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status409Conflict,
                c.BookingStatus == "Cancelled" ? "This booking is already cancelled." : $"A {c.BookingStatus.ToLowerInvariant()} booking cannot be cancelled.",
                c.BookingStatus == "Cancelled" ? "ALREADY_CANCELLED" : "BOOKING_NOT_CANCELLABLE");
        if (c.PickupDateTime is { } pickup && pickup <= DateTime.Now)
            return ResponseFactory.Failure<CancelBookingResponse>(StatusCodes.Status409Conflict,
                "This trip has already started or completed and cannot be cancelled.", "BOOKING_NOT_CANCELLABLE");
        return null;
    }

    /// <summary>Full refund well before pickup, a percentage closer to it, nothing inside the last window. Unpaid bookings refund nothing.</summary>
    private decimal CalculateRefund(BookingCancellationContext c, DateTime now)
    {
        if (c.AmountPaid <= 0 || c.PickupDateTime is not { } pickup) return 0m;

        var hoursToPickup = (pickup - now).TotalHours;
        if (hoursToPickup >= BookingSettings.FullRefundHoursBeforePickup(configuration)) return Round(c.AmountPaid);
        if (hoursToPickup >= BookingSettings.PartialRefundHoursBeforePickup(configuration)) return Round(c.AmountPaid * Math.Clamp(BookingSettings.PartialRefundPercent(configuration), 0m, 100m) / 100m);
        return 0m;
    }

    private static (string Message, string Code)? Validate(SaveBookingPaymentRequest r, decimal platformPercent, out BookingAmounts? amounts)
    {
        amounts = null;

        if (r.ClientRequestId == Guid.Empty)
            return ("ClientRequestId (GUID) is required.", "INVALID_CLIENT_REQUEST_ID");
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Trim().Length > 200)
            return ("Name is required (max 200 characters).", "INVALID_NAME");
        if (!MobileNumberHelper.IsValidMobile(r.PhoneNumber))
            return ("A valid phone number is required.", "INVALID_PHONE");
        if (!IsValidEmail(r.Email))
            return ("A valid email is required.", "INVALID_EMAIL");
        if (!string.IsNullOrWhiteSpace(r.AlternateEmail) && !IsValidEmail(r.AlternateEmail))
            return ("Alternate email is not valid.", "INVALID_ALTERNATE_EMAIL");

        if (r.HasGST)
        {
            if (string.IsNullOrWhiteSpace(r.GSTNumber) || !GstinPattern().IsMatch(r.GSTNumber.Trim().ToUpperInvariant()))
                return ("A valid 15-character GST number is required.", "INVALID_GST_NUMBER");
            if (string.IsNullOrWhiteSpace(r.GSTCompanyName))
                return ("GST company name is required.", "INVALID_GST_COMPANY");
        }

        if (string.IsNullOrWhiteSpace(r.TripType))
            return ("TripType is required.", "INVALID_TRIP_TYPE");
        if (TripModes.Normalize(r.TripType) == TripModes.MultiCity)
        {
            // Validated as stored: every leg after Leg 1 starts at the previous leg's drop-off.
            if (MultiCityRules.Validate(r.Legs is null ? null : MultiCityRules.Chain(r.Legs), requireCoordinates: false) is { } invalidLegs)
                return invalidLegs;
            if (r.Legs![0].PickupDate != DateOnly.FromDateTime(r.PickupDateTime))
                return ("PickupDateTime must be on the pickup date of leg 1.", "MULTICITY_LEG_DATE_MISMATCH");
            // The yard-to-yard km the fare was calculated on (availableCabListing TotalCalculatedKm) is stored with the booking.
            if (r.TotalCalculatedKm is not (> 0 and <= MaxKm))
                return ("TotalCalculatedKm (from availableCabListing) is required for a MultiCity booking.", "MULTICITY_TOTAL_KM_REQUIRED");
            if (r.CustomerJourneyKm is < 0 or > MaxKm || r.YardToPickupKm is < 0 or > MaxKm || r.YardReturnKm is < 0 or > MaxKm || r.YardId is <= 0)
                return ("MultiCity distance details are invalid.", "MULTICITY_INVALID_DISTANCE");
            if (r.Legs.Any(l => l?.DistanceKm is < 0 or > MaxKm))
                return ("MultiCity leg distances are invalid.", "MULTICITY_INVALID_DISTANCE");
            if (ValidateMultiCityBookingLegs(r) is { } invalidBookingLegs)
                return invalidBookingLegs;
        }
        if (r.FromCityId <= 0 || r.ToCityId <= 0)
            return ("FromCityId and ToCityId are required.", "INVALID_CITY");
        if (r.PickupDateTime <= DateTime.Now)
            return ("PickupDateTime must be in the future.", "INVALID_PICKUP_DATETIME");
        if (r.DropDate is { } drop && drop < DateOnly.FromDateTime(r.PickupDateTime))
            return ("DropDate cannot be before the pickup date.", "INVALID_DROP_DATE");
        if (TripModes.Normalize(r.TripType) == TripModes.RoundTrip && ValidateRoundTrip(r) is { } invalidRoundTrip)
            return invalidRoundTrip;
        if (string.IsNullOrWhiteSpace(r.PickupLocation) || string.IsNullOrWhiteSpace(r.DropLocation))
            return ("PickupLocation and DropLocation are required.", "INVALID_LOCATION");
        if (r.RouteDetails is { } route && !IsValidRoute(route))
            return ("RouteDetails are invalid.", "INVALID_ROUTE_DETAILS");

        if (r.VendorId <= 0 || r.VehicleId <= 0 || r.VehicleDetailsId <= 0 || r.VehicleCategoryId <= 0 || r.VehicleBrandId <= 0)
            return ("Vendor and vehicle identifiers are required.", "INVALID_VEHICLE");
        if (string.IsNullOrWhiteSpace(r.VehicleName))
            return ("VehicleName is required.", "INVALID_VEHICLE_NAME");

        if (!Enum.IsDefined(typeof(PaymentOption), r.PaymentOption))
            return ("PaymentOption must be PartPay or FullPay.", "INVALID_PAYMENT_OPTION");

        if (r.DiscountAmount < 0 || r.BaseFare <= 0 || r.DriverAllowance < 0 || r.AddOnsTotalAmount < 0 || r.GSTAmount < 0)
            return ("Fare amounts are invalid.", "INVALID_FARE");

        var addOns = r.AddOns ?? [];
        foreach (var addOn in addOns)
        {
            if (addOn.AddOnId <= 0 || string.IsNullOrWhiteSpace(addOn.AddOnName) || string.IsNullOrWhiteSpace(addOn.PriceType) || addOn.UnitPrice < 0 || addOn.CalculatedAmount < 0)
                return ("One or more selected add-ons are invalid.", "INVALID_ADDON");
        }
        if (addOns.Select(a => a.AddOnId).Distinct().Count() != addOns.Count)
            return ("Duplicate add-ons are not allowed.", "DUPLICATE_ADDON");

        var addOnsSum = Round(addOns.Sum(a => a.CalculatedAmount));
        if (Math.Abs(addOnsSum - Round(r.AddOnsTotalAmount)) > Tolerance)
            return ("AddOnsTotalAmount does not match the selected add-ons.", "ADDONS_TOTAL_MISMATCH");

        // PlatformAmount is the value availableCabListing returned; it is not recalculated here, only sanity-checked:
        // never negative, and never more than the configured percentage of the base fare (so a client cannot inflate it).
        var platformAmount = Round(r.PlatformAmount);
        if (platformAmount < 0)
            return ("PlatformAmount is invalid.", "INVALID_PLATFORM_AMOUNT");
        if (platformAmount > Round(r.BaseFare + r.GSTAmount * platformPercent / 100m) + Tolerance)
            return ("PlatformAmount does not match the configured platform fee.", "INVALID_PLATFORM_AMOUNT");

        var total = Round(r.BaseFare + r.DriverAllowance + addOnsSum + r.GSTAmount + platformAmount - r.DiscountAmount);
        if (total <= 0)
            return ("TotalFare must be greater than zero.", "INVALID_TOTAL_FARE");
        if (Math.Abs(total - Round(r.TotalFare)) > Tolerance)
            return ("TotalFare does not match the fare breakup.", "TOTAL_FARE_MISMATCH");

        var payNow = r.PaymentOption == PaymentOption.PartPay.ToString() ? Round(total * PartPayPercent / 100m) : total;
        amounts = new BookingAmounts(total, payNow, Round(total - payNow));
        return null;
    }

    /// <summary>The located points of the booking: MultiCity legs, else the Google route details. Free-text locations cannot be checked.</summary>
    private static List<LocationToValidate> BookingLocations(SaveBookingPaymentRequest r)
    {
        var locations = new List<LocationToValidate>();
        if (TripModes.Normalize(r.TripType) == TripModes.MultiCity && r.Legs is { Count: > 0 } legs)
        {
            for (var i = 0; i < legs.Count; i++)
            {
                locations.Add(new(legs[i].PickupPlaceId, legs[i].PickupLatitude, legs[i].PickupLongitude, $"Leg {i + 1} pickup ({legs[i].PickupCity})"));
                locations.Add(new(legs[i].DropPlaceId, legs[i].DropLatitude, legs[i].DropLongitude, $"Leg {i + 1} drop-off ({legs[i].DropoffCity})"));
            }
            return locations;
        }

        if (r.RouteDetails is { } route)
        {
            locations.Add(new(route.PickupPlaceId, (decimal)route.PickupLatitude, (decimal)route.PickupLongitude, "The pickup location"));
            // Local rentals return to the pickup; the drop point is checked only when it is a different place.
            if (TripModes.Normalize(r.TripType) != TripModes.Local || route.DropPlaceId != route.PickupPlaceId
                || route.DropLatitude != route.PickupLatitude || route.DropLongitude != route.PickupLongitude)
                locations.Add(new(route.DropPlaceId, (decimal)route.DropLatitude, (decimal)route.DropLongitude, "The drop location"));
        }
        return locations;
    }

    /// <summary>Where the vehicle has to go first: Leg 1's pickup for MultiCity, else the route's pickup, else the request's.</summary>
    internal static (decimal? Latitude, decimal? Longitude) BookingDrop(SaveBookingPaymentRequest r)
    {
        if (TripModes.Normalize(r.TripType) == TripModes.MultiCity && r.Legs is { Count: > 0 } legs && legs[^1] is { } last)
            return (last.DropLatitude, last.DropLongitude);
        if (r.RouteDetails is { } route && IsValidCoordinate(route.DropLatitude, route.DropLongitude))
            return ((decimal)route.DropLatitude, (decimal)route.DropLongitude);
        return (null, null);
    }

    internal static (decimal? Latitude, decimal? Longitude) BookingPickup(SaveBookingPaymentRequest r)
    {
        if (TripModes.Normalize(r.TripType) == TripModes.MultiCity && r.Legs is { Count: > 0 } legs && legs[0] is { } first)
            return (first.PickupLatitude, first.PickupLongitude);
        if (r.RouteDetails is { } route && IsValidCoordinate(route.PickupLatitude, route.PickupLongitude))
            return ((decimal)route.PickupLatitude, (decimal)route.PickupLongitude);
        return (r.PickupLatitude, r.PickupLongitude);
    }

    private static bool IsValidRoute(TaxHi.Application.Models.Maps.BookingRouteDetailsDto r) =>
        IsValidCoordinate(r.PickupLatitude, r.PickupLongitude)
        && IsValidCoordinate(r.DropLatitude, r.DropLongitude)
        && r.GoogleDistanceKm is >= 0 and <= 99999
        && r.GoogleDurationMinutes is >= 0 and <= 100000
        && (r.PickupPlaceId?.Length ?? 0) <= 300
        && (r.DropPlaceId?.Length ?? 0) <= 300
        && (r.EncodedPolyline?.Length ?? 0) <= 200000;

    private static bool IsValidCoordinate(double lat, double lng) =>
        double.IsFinite(lat) && double.IsFinite(lng) && lat is >= -90 and <= 90 && lng is >= -180 and <= 180;

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320) return false;
        return MailAddress.TryCreate(email.Trim(), out var parsed) && parsed.Address == email.Trim();
    }
}
