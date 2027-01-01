using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Data;
using System.Xml.Linq;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using TaxHi.Infrastructure.Models;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingRepository(
    IDbConnection connection,
    IConfiguration configuration,
    IScheduleTravelService? scheduleService = null) : IBookingRepository
{
    private const int MaxDeadlockAttempts = 3;
    private const int MaxBookingNoAttempts = 5;



    /// <summary>
    /// @RouteDurationMinutes of USP_SaveBookingPayment, sent for RoundTrip only: the procedure derives the outbound row's EndingTime and the
    /// return row's StartingTime from it, and treats NULL as 0 (start = end). Null = not sent.
    /// </summary>
    internal static int? RoundTripRouteMinutes(SaveBookingPaymentRequest request) =>
        TripModes.Normalize(request.TripType) == TripModes.RoundTrip && request.ReturnRouteMinutes is > 0 and <= 100000
            ? request.ReturnRouteMinutes
            : null;

    /// <summary>
    /// The new booking's pickup for USP_SaveBookingPayment's same-day availability check (the listing uses the same location):
    /// the route details' pickup, or for MultiCity (no route details) Leg 1's pickup. Null = not sent, so the procedure
    /// keeps its date-based check.
    /// </summary>
    internal static (string? PlaceId, decimal? Latitude, decimal? Longitude)? NewPickupLocation(SaveBookingPaymentRequest request)
    {
        if (request.RouteDetails is { } route)
            return Location(route.PickupPlaceId, (decimal)Math.Clamp(route.PickupLatitude, -90, 90), (decimal)Math.Clamp(route.PickupLongitude, -180, 180));

        return TripModes.Normalize(request.TripType) == TripModes.MultiCity && request.Legs is [{ } first, ..]
            ? Location(first.PickupPlaceId, first.PickupLatitude, first.PickupLongitude)
            : null;
    }

    private static (string? PlaceId, decimal? Latitude, decimal? Longitude)? Location(string? placeId, decimal? latitude, decimal? longitude)
    {
        var id = string.IsNullOrWhiteSpace(placeId) ? null : placeId.Trim();
        var hasCoordinates = latitude is >= -90 and <= 90 and not 0 && longitude is >= -180 and <= 180 and not 0;
        return id is null && !hasCoordinates ? null : (id, hasCoordinates ? latitude : null, hasCoordinates ? longitude : null);
    }

    /// <summary>
    /// The new booking as the travel-time check sees it. A round trip ends at its pickup, MultiCity at its last drop-off;
    /// a Local trip's end location is not known.
    /// </summary>
    internal static ScheduleQuery ScheduleOf(SaveBookingPaymentRequest request)
    {
        var pickup = NewPickupLocation(request);
        var mode = TripModes.Normalize(request.TripType);
        var end = mode switch
        {
            TripModes.Local => null,
            TripModes.RoundTrip => pickup,
            TripModes.MultiCity => request.Legs is [.., { } last]
                ? Location(last.DropPlaceId, last.DropLatitude, last.DropLongitude)
                : null,
            _ => request.RouteDetails is { } route
                ? Location(route.DropPlaceId, (decimal)Math.Clamp(route.DropLatitude, -90, 90), (decimal)Math.Clamp(route.DropLongitude, -180, 180))
                : null
        };

        return new ScheduleQuery
        {
            VendorId = request.VendorId,
            VehicleDetailsId = request.VehicleDetailsId,
            PickupDateTime = request.PickupDateTime,
            EndDateTime = request.ReturnDateTime,
            PickupPlaceId = pickup?.PlaceId,
            PickupLatitude = pickup?.Latitude,
            PickupLongitude = pickup?.Longitude,
            EndPlaceId = end?.PlaceId,
            EndLatitude = end?.Latitude,
            EndLongitude = end?.Longitude
        };
    }

    // Not wrapped in a client transaction: USP_SaveBookingPayment owns its transaction (with the per-vehicle
    // lock) and, for a repeated ClientRequestId, rolls back in its CATCH block and then returns the existing
    // booking. Inside an outer transaction that idempotent path would fail with error 266, so the procedure's
    // own BEGIN/COMMIT/ROLLBACK stays in charge; any failure there is already rolled back server-side.
    public async Task<SaveBookingPaymentResponse> SaveBookingPaymentAsync(
        SaveBookingPaymentRequest request,
        int userId,
        BookingAmounts amounts,
        string bookingNo,
        string tripCode,
        CancellationToken cancellationToken = default)
    {
        var addOns = request.AddOns is { Count: > 0 }
            ? new XElement("AddOns", request.AddOns.Select(addOn =>
                new XElement("AddOn",
                    new XElement("AddOnId", addOn.AddOnId),
                    new XElement("AddOnName", addOn.AddOnName),
                    new XElement("PriceType", addOn.PriceType),
                    new XElement("UnitPrice", addOn.UnitPrice),
                    new XElement("CalculatedAmount", addOn.CalculatedAmount)
                ))).ToString(SaveOptions.DisableFormatting)
            : null;

        // MultiCity only: one <Leg> per selected leg, saved by the procedure as ordered VehicleBookingDetails rows. NULL for every
        // other trip type, which keeps the procedure on its single-row path.
        var multiCityLegs = TripModes.Normalize(request.TripType) == TripModes.MultiCity && request.MultiCityLegs is { Count: > 0 }
            ? new XElement("Legs", request.MultiCityLegs.Select((leg, i) =>
            {
                var element = new XElement("Leg", new XElement("OrderNo", leg.OrderNo ?? i + 1));
                if (leg.PickUpCityId is { } pickupId) element.Add(new XElement("PickUpCityId", pickupId));
                if (leg.DropCityId is { } dropId) element.Add(new XElement("DropCityId", dropId));
                element.Add(new XElement("PickUpCity", leg.PickUpCity?.Trim()));
                element.Add(new XElement("DropCity", leg.DropCity?.Trim()));
                if (leg.JourneyDate is { } date) element.Add(new XElement("JourneyDate", date.ToString("yyyy-MM-dd")));
                if (!string.IsNullOrWhiteSpace(leg.StartingTime)) element.Add(new XElement("StartingTime", leg.StartingTime.Trim()));
                if (!string.IsNullOrWhiteSpace(leg.EndingTime)) element.Add(new XElement("EndingTime", leg.EndingTime.Trim()));
                return element;
            })).ToString(SaveOptions.DisableFormatting)
            : null;

        var parameters = new DynamicParameters();

        parameters.Add("ClientRequestId", request.ClientRequestId, DbType.Guid);

        // BIGINT in SQL Server
        parameters.Add("UserId", (long)userId, DbType.Int64);

        parameters.Add("Name", request.Name.Trim(), DbType.String);
        parameters.Add("PhoneNumber", request.PhoneNumber.Trim(), DbType.String);
        parameters.Add("Email", request.Email.Trim(), DbType.String);
        parameters.Add("AlternateEmail", request.AlternateEmail, DbType.String);
        parameters.Add("HasGST", request.HasGST, DbType.Boolean);

        parameters.Add(
            "GSTNumber",
            request.HasGST ? request.GSTNumber?.Trim().ToUpperInvariant() : null,
            DbType.String);

        parameters.Add(
            "GSTCompanyName",
            request.HasGST ? request.GSTCompanyName?.Trim() : null,
            DbType.String);

        parameters.Add("TripType", request.TripType.Trim(), DbType.String);
        parameters.Add("FromCityId", request.FromCityId, DbType.Int32);
        parameters.Add("ToCityId", request.ToCityId, DbType.Int32);
        parameters.Add("Route", request.Route, DbType.String);

        parameters.Add("PickupDateTime", request.PickupDateTime, DbType.DateTime2);

        parameters.Add(
            "ReturnDateTime",
            request.ReturnDateTime ?? request.PickupDateTime,
            DbType.DateTime2);

        parameters.Add(
            "DropDate",
            request.DropDate?.ToDateTime(TimeOnly.MinValue),
            DbType.Date);

        // Sent only when a RoundTrip chose one (needs BookingDropTime.sql deployed); otherwise the call is unchanged.
        if (request.DropTime is { } dropTime)
            parameters.Add("DropTime", dropTime.ToTimeSpan(), DbType.Time);

        parameters.Add("PickupLocation", request.PickupLocation.Trim(), DbType.String);
        parameters.Add("DropLocation", request.DropLocation.Trim(), DbType.String);
        parameters.Add("VendorId", request.VendorId, DbType.Int32);
        parameters.Add("VehicleId", request.VehicleId, DbType.Int32);
        parameters.Add("VehicleDetailsId", request.VehicleDetailsId, DbType.Int32);
        parameters.Add("VehicleCategoryId", request.VehicleCategoryId, DbType.Int32);
        parameters.Add("VehicleBrandId", request.VehicleBrandId, DbType.Int32);
        parameters.Add("VehicleName", request.VehicleName.Trim(), DbType.String);
        parameters.Add("FuelType", request.FuelType, DbType.String);
        parameters.Add("PaymentOption", request.PaymentOption, DbType.String);

        parameters.Add(
            "CouponCode",
            string.IsNullOrWhiteSpace(request.CouponCode)
                ? null
                : request.CouponCode.Trim(),
            DbType.String);

        parameters.Add("DiscountAmount", request.DiscountAmount, DbType.Decimal);
        parameters.Add("BaseFare", request.BaseFare, DbType.Decimal);
        parameters.Add("DriverAllowance", request.DriverAllowance, DbType.Decimal);
        parameters.Add("AddOnsTotalAmount", request.AddOnsTotalAmount, DbType.Decimal);
        parameters.Add("GSTAmount", request.GSTAmount, DbType.Decimal);
        // Saved as received from the listing flow (already validated by the service); never recalculated.
        parameters.Add("PlatformAmount", Math.Round(request.PlatformAmount, 2, MidpointRounding.AwayFromZero), DbType.Decimal);
        parameters.Add("TotalFare", amounts.TotalFare, DbType.Decimal);
        parameters.Add("PayableNowAmount", amounts.PayableNowAmount, DbType.Decimal);
        parameters.Add("BalancePayableAmount", amounts.BalancePayableAmount, DbType.Decimal);
        parameters.Add("BookingNo", bookingNo, DbType.String);
        parameters.Add("TripCode", tripCode, DbType.AnsiString, size: 50);
        parameters.Add("AddOns", addOns, DbType.Xml);
        // Sent only for MultiCity (needs USP_SaveBookingPayment_MultiCity.sql deployed); every other trip type is unchanged.
        if (multiCityLegs is not null)
            parameters.Add("MultiCityLegs", multiCityLegs, DbType.Xml);
        if (RoundTripRouteMinutes(request) is { } routeMinutes)
            parameters.Add("RouteDurationMinutes", routeMinutes, DbType.Int32);
        parameters.Add("HoldMinutes", BookingSettings.HoldDurationMinutes(configuration), DbType.Int32);
        parameters.Add("LockTimeoutMs", BookingSettings.LockTimeoutMilliseconds(configuration), DbType.Int32);
        parameters.Add("AirportCharges", 0, DbType.Decimal);
        if (NewPickupLocation(request) is { } pickup)
        {
            parameters.Add("PickupPlaceId", pickup.PlaceId, DbType.String, size: 300);
            parameters.Add("PickupLatitude", pickup.Latitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("PickupLongitude", pickup.Longitude, DbType.Decimal, precision: 9, scale: 6);
        }

        // The listing's travel-time check again, so the procedure can re-apply it under the vehicle lock.
        if (scheduleService is not null
            && await scheduleService.CheckAsync(ScheduleOf(request), cancellationToken) is { } schedule)
        {
            parameters.Add("ScheduleTravel", schedule.TravelXml, DbType.Xml);
            parameters.Add("TripEndPlaceId", schedule.Trip.EndPlaceId?.Trim(), DbType.String, size: 300);
            parameters.Add("TripEndLatitude", schedule.Trip.EndLatitude, DbType.Decimal, precision: 9, scale: 6);
            parameters.Add("TripEndLongitude", schedule.Trip.EndLongitude, DbType.Decimal, precision: 9, scale: 6);
        }

        var command = new CommandDefinition(
            "USP_SaveBookingPayment",
            parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        // Retry handling
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await connection.QuerySingleAsync<SaveBookingPaymentResponse>(
                    command);
            }
            catch (SqlException ex) when (
                ex.Number == 1205 &&
                attempt < MaxDeadlockAttempts)
            {
                await Task.Delay(
                    Random.Shared.Next(20, 80) * attempt,
                    cancellationToken);
            }
            catch (SqlException ex) when (
                ex.Number == 50007 &&
                attempt < MaxBookingNoAttempts)
            {
                parameters.Add(
                    "TripCode",
                    GetTripCode(),
                    DbType.AnsiString,
                    size: 50);
            }
            catch (SqlException ex) when (
                (ex.Number is 2601 or 2627) &&
                ex.Message.Contains(
                    "BookingNo",
                    StringComparison.OrdinalIgnoreCase) &&
                attempt < MaxBookingNoAttempts)
            {
                parameters.Add(
                    "BookingNo",
                    GenerateBookingNo(),
                    DbType.String);
            }
        }
    }



    public async Task<(VendorConfig? Config, IReadOnlyList<VendorItem> Items)> GetVendorConfigurationAsync(
        int? vendorId, int? vehicleBrandId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("VendorId", vendorId, DbType.Int32);
        parameters.Add("VehicleBrandId", vehicleBrandId, DbType.Int32);

        var command = new CommandDefinition(
            "USP_GetVendorConfiguration",
            parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        using var resultSets = await connection.QueryMultipleAsync(command);
        var config = await resultSets.ReadFirstOrDefaultAsync<VendorConfig>();
        var items = (await resultSets.ReadAsync<VendorItem>()).AsList();
        return (config, items);
    }

    public async Task<BookingListResponseDto> GetBookingsAsync(
    int userId,
    int? vendorId,
    string mode,
    int currentPage,
    int pageSize,
    CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("UserId", userId, DbType.Int32);
        parameters.Add("VendorId", vendorId, DbType.Int32);
        parameters.Add("Mode", mode, DbType.AnsiString, size: 20);
        parameters.Add("CurrentPage", currentPage, DbType.Int32);
        parameters.Add("PageSize", pageSize, DbType.Int32);

        // PickupDateTime is stored and validated against server-local time.
        parameters.Add("CurrentDateTime", DateTime.Now, DbType.DateTime2);

        var command = new CommandDefinition(
            "USP_GetUserBookings",
            parameters,
            commandType: CommandType.StoredProcedure,
            commandTimeout: DatabaseSettings.LongCommandTimeoutSeconds(configuration),
            cancellationToken: cancellationToken);

        using var resultSets = await connection.QueryMultipleAsync(command);

        var rows = (await resultSets.ReadAsync<BookingDto>()).AsList();
        var meta = await resultSets.ReadSingleOrDefaultAsync<BookingListMetadata>();
        var counts = await resultSets.ReadSingleOrDefaultAsync<BookingTabCounts>();

        return new BookingListResponseDto
        {
            Mode = meta?.Mode ?? mode,
            CurrentPage = meta?.CurrentPage ?? currentPage,
            PageSize = meta?.PageSize ?? pageSize,
            TotalRecords = meta?.TotalRecords ?? rows.Count,
            TotalPages = meta?.TotalPages ?? (rows.Count == 0 ? 0 : 1),
            UpcomingCount = counts?.UpcomingCount ?? 0,
            CurrentCount = counts?.CurrentCount ?? 0,
            HistoryCount = counts?.HistoryCount ?? 0,
            Items = rows
        };
    }

    // ---------------------------------------------------------------- Razorpay payment state (database/RazorpayPayment.sql)

    public async Task<BookingPaymentContext?> GetPaymentContextAsync(
        long? bookingId, string? gatewayOrderId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", bookingId is { } id ? (int?)id : null, DbType.Int32);
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);

        return await connection.QuerySingleOrDefaultAsync<BookingPaymentContext>(new CommandDefinition(
            "USP_GetBookingPaymentContext", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task<string> SetGatewayOrderAsync(
        long bookingPaymentId, string gatewayOrderId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingPaymentId", bookingPaymentId, DbType.Int64);
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);

        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleAsync<string>(new CommandDefinition(
                "USP_SetBookingPaymentGatewayOrder", parameters, transaction: transaction,
                commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<GatewayPaymentResult> ConfirmGatewayPaymentAsync(
        string gatewayOrderId, string gatewayPaymentId, long? amountPaise, string? paymentMethod,
        string? eventId, string? eventType, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);
        parameters.Add("GatewayPaymentId", gatewayPaymentId, DbType.AnsiString, size: 64);
        parameters.Add("AmountPaise", amountPaise, DbType.Int64);
        parameters.Add("PaymentMethod", paymentMethod, DbType.String, size: 50);
        parameters.Add("EventId", eventId, DbType.AnsiString, size: 100);
        parameters.Add("EventType", eventType, DbType.AnsiString, size: 60);
        parameters.Add("HoldMinutes", BookingSettings.HoldDurationMinutes(configuration), DbType.Int32);
        parameters.Add("LockTimeoutMs", BookingSettings.LockTimeoutMilliseconds(configuration), DbType.Int32);
        // A lapsed booking is re-validated by the procedure, with the travel-time check too.
        if (scheduleService is not null
            && await scheduleService.CheckAsync(new ScheduleQuery { GatewayOrderId = gatewayOrderId }, cancellationToken) is { } schedule)
            parameters.Add("ScheduleTravel", schedule.TravelXml, DbType.Xml);
        return await RunGatewayProcedureAsync("USP_ConfirmBookingGatewayPayment", parameters, cancellationToken);
    }

    public Task<GatewayPaymentResult> CancelPaymentAttemptAsync(
        long bookingId, long userId, string? reason, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", bookingId is > 0 and <= int.MaxValue ? (int)bookingId : 0, DbType.Int32);
        parameters.Add("UserId", userId, DbType.Int64);
        parameters.Add("Reason", reason is { Length: > 500 } ? reason[..500] : reason, DbType.String, size: 500);
        return RunGatewayProcedureAsync("USP_CancelBookingPayment", parameters, cancellationToken);
    }

    public async Task<int> ExpireLapsedHoldsAsync(int graceMinutes, int batchSize, CancellationToken cancellationToken = default)
    {
        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleAsync<int>(new CommandDefinition(
                "USP_ExpireBookingHolds",
                new { GraceMinutes = graceMinutes, BatchSize = batchSize },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public async Task<RazorpayWebhookEventStatus?> GetRazorpayWebhookStatusAsync(
        string gatewayOrderId, string? gatewayPaymentId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);
        parameters.Add("GatewayPaymentId", gatewayPaymentId, DbType.AnsiString, size: 64);
        return await connection.QueryFirstOrDefaultAsync<RazorpayWebhookEventStatus>(new CommandDefinition(
            "usp_GetRazorpayWebhookPaymentStatus", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public async Task<bool> IsFirstCapturedWebhookEventAsync(
        string gatewayOrderId, string eventId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);
        parameters.Add("EventId", eventId, DbType.AnsiString, size: 100);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition(
            "usp_IsFirstRazorpayCapturedEvent", parameters, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    public Task<GatewayPaymentResult> FailGatewayPaymentAsync(
        string gatewayOrderId, string? gatewayPaymentId, string? reason,
        string? eventId, string? eventType, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("GatewayOrderId", gatewayOrderId, DbType.AnsiString, size: 64);
        parameters.Add("GatewayPaymentId", gatewayPaymentId, DbType.AnsiString, size: 64);
        parameters.Add("Reason", reason is { Length: > 500 } ? reason[..500] : reason, DbType.String, size: 500);
        parameters.Add("EventId", eventId, DbType.AnsiString, size: 100);
        parameters.Add("EventType", eventType, DbType.AnsiString, size: 60);
        return RunGatewayProcedureAsync("USP_FailBookingGatewayPayment", parameters, cancellationToken);
    }

    private async Task<GatewayPaymentResult> RunGatewayProcedureAsync(
        string procedure, DynamicParameters parameters, CancellationToken cancellationToken)
    {
        // One transaction per attempt: a deadlock victim's transaction is already rolled back by SQL Server,
        // so each retry starts clean.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await connection.ExecuteInTransactionAsync(transaction =>
                    connection.QuerySingleAsync<GatewayPaymentResult>(new CommandDefinition(
                        procedure, parameters, transaction: transaction,
                        commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken)),
                    cancellationToken);
            }
            catch (SqlException ex) when (ex.Number == 1205 && attempt < MaxDeadlockAttempts)
            {
                await Task.Delay(Random.Shared.Next(20, 80) * attempt, cancellationToken);
            }
        }
    }

    // ------------------------------------------------------------------ cancellation

    public async Task<BookingCancellationContext?> GetCancellationContextAsync(
        long bookingId, long userId, CancellationToken cancellationToken = default)
    {
        // TaxHiBEBookings.BookingId is INT; anything larger cannot exist.
        if (bookingId is <= 0 or > int.MaxValue) return null;

        return await connection.QuerySingleOrDefaultAsync<BookingCancellationContext>(new CommandDefinition(
            "USP_GetBookingCancellationContext",
            new { BookingId = (int)bookingId, UserId = userId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    public async Task<BookingCancellationResult> CancelBookingAsync(
        long bookingId, long userId, long? tripId, string reason, string? remarks,
        decimal refundAmount, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("BookingId", (int)bookingId, DbType.Int32);
        parameters.Add("UserId", userId, DbType.Int64);
        parameters.Add("Reason", reason, DbType.String);
        parameters.Add("Remarks", remarks, DbType.String);

        return await connection.ExecuteInTransactionAsync(transaction =>
            connection.QuerySingleAsync<BookingCancellationResult>(new CommandDefinition(
                "USP_CancelBooking",
                parameters,
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    private const string TripCodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const int TripCodeLength = 10;

    /// <summary>Random 10-character uppercase alphanumeric TripCode (cryptographically random, unbiased).</summary>
    public static string GetTripCode() =>
        string.Create(TripCodeLength, 0, static (span, _) =>
            System.Security.Cryptography.RandomNumberGenerator.GetItems<char>(TripCodeAlphabet, span));

    // Format: M{MM}{yy}-{8 random digits}, e.g. M1126-13334779
    public static string GenerateBookingNo() =>
        $"T{DateTime.Now:MM}{DateTime.Now:yy}-{Random.Shared.Next(10000000, 99999999)}";
}
