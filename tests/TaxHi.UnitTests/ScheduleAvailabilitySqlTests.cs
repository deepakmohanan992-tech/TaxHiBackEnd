using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Models.Maps;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>
/// Location-based sequential availability against the real procedures (TAXHI_TEST_DB with ScheduleAvailability.sql applied).
/// Everything is inside one transaction that is never committed; vendor 26's car 116 on a date nothing else is booked.
/// </summary>
public sealed class ScheduleAvailabilitySqlTests : IAsyncLifetime
{
    private const int Vendor = 26, Category = 9, Car = 116;
    private static readonly DateOnly Day = new(2027, 3, 3);

    private sealed record Place(decimal Lat, decimal Lng);
    private static readonly Place Kochi = new(9.931200m, 76.267300m);
    private static readonly Place Muvattupuzha = new(9.989400m, 76.579000m);
    private static readonly Place Kottayam = new(9.591600m, 76.522200m);
    private static readonly Place Thrissur = new(10.527600m, 76.214400m);

    private SqlConnection _connection = null!;
    private SearchRepository _repository = null!;
    private FakeMaps _maps = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(DatabaseFactAttribute.Variable);
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        _connection = new SqlConnection(connectionString);
        await _connection.OpenAsync();
        await _connection.ExecuteAsync("BEGIN TRANSACTION;");
        await _connection.ExecuteAsync("UPDATE TaxhiBEVendorConfig SET MaxPickupDistanceKm = NULL WHERE VendorId = @Vendor;", new { Vendor });
        _repository = new SearchRepository(_connection, new ConfigurationBuilder().Build());
        _maps = new FakeMaps();
    }

    public async Task DisposeAsync()
    {
        if (_connection is null) return;
        await _connection.ExecuteAsync("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;");
        await _connection.DisposeAsync();
    }

    private ScheduleTravelService Schedule() =>
        new(_connection, _maps, new MemoryCache(new MemoryCacheOptions()), NullLogger<ScheduleTravelService>.Instance);

    /// <summary>A confirmed operator journey of the car. A null place is a journey whose location was never recorded.</summary>
    private Task<int> SeedAsync(string start, string end, Place? from, Place? to, int day = 0, int status = 1) =>
        _connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO VehicleTripMaster (VendorId, FromDate, ToDate, NoOfDays, VehicleCategoryId, VehicleBrandId, VehicleDetailsId,
                                           RegistrationNo, CreatedByUserId, CreatedOn, VehicleTripStatusId)
            SELECT @Vendor, @Date, @Date, 1, @Category, VehicleBrandId, VehicleDetailsId, 'TEST', 1, GETDATE(), @status
            FROM TransportVendorVehilceDetails WHERE VehicleDetailsId = @Car;
            DECLARE @Trip INT = SCOPE_IDENTITY();
            INSERT INTO VehicleBookingMaster (VehicleTripMasterId, VehicleTripGuestMasterId, VehicleTripBookStatusId, IsMasterBooking)
            VALUES (@Trip, (SELECT MIN(VehicleTripGuestMasterId) FROM VehicleTripGuestMaster), @status, 1);
            INSERT INTO VehicleBookingDetails (VehicleBookingMasterId, Day, IsNoMovement, JourneyDate, PickUpCity, DropCity,
                                               VehicleTimeTypeId, StartingTime, EndingTime, OrderNo,
                                               GooglePickUpLat, GooglePickUpLng, GoogleDropLat, GoogleDropLng)
            VALUES (SCOPE_IDENTITY(), 1, 0, @Date, 'A', 'B', 1, @start, @end, 1, @fromLat, @fromLng, @toLat, @toLng);
            SELECT @Trip;
            """,
            new
            {
                Vendor, Category, Car, start, end, status,
                fromLat = from?.Lat, fromLng = from?.Lng, toLat = to?.Lat, toLng = to?.Lng,
                Date = Day.AddDays(day).ToDateTime(TimeOnly.MinValue)
            });

    /// <summary>The listing card of the car for a pickup at <paramref name="pickup"/>, with the travel-time check.</summary>
    private async Task<bool> IsOfferedAsync(string time, Place pickup, Place? drop = null, int minutes = 60,
        string mode = "Oneway", bool travelCheck = true)
    {
        drop ??= Kochi;
        var date = Day.ToDateTime(TimeOnly.Parse(time));
        var end = mode == "RoundTrip" ? pickup : mode == "Local" ? null : drop;
        var schedule = travelCheck
            ? await Schedule().CheckAsync(new ScheduleQuery
            {
                VendorId = Vendor, VehicleDetailsId = Car, PickupDateTime = date, EndDateTime = date.AddMinutes(minutes),
                PickupLatitude = pickup.Lat, PickupLongitude = pickup.Lng, EndLatitude = end?.Lat, EndLongitude = end?.Lng
            })
            : null;

        var result = await _repository.GetAvailableCabListingAsync(new AvailableCabListingRequestDto
        {
            CurrentPage = 1, PageSize = 50, VendorId = Vendor, VehicleType = [Category], VehicleDetailsId = Car,
            FromDate = Day, ToDate = Day, PickupTime = TimeOnly.Parse(time), Schedule = schedule,
            Mode = mode == "Local" ? "Local" : null, IsMultiCity = mode == "MultiCity",
            PickupLatitude = pickup.Lat, PickupLongitude = pickup.Lng, DropLatitude = drop.Lat, DropLongitude = drop.Lng
        }, 40m,
            mode == "Local" ? null : new TripContext(mode == "MultiCity" ? "Oneway" : mode, 100)
            {
                AirportTerminalId = mode == "Airport" ? 1 : null, AirportDirection = mode == "Airport" ? "Drop" : null
            },
            [new YardDistance(1, 30m, 30m), new YardDistance(2, 28m, 28m)]);

        return Assert.Single(result.Items).AvailabilityStatus == "Available";
    }

    // ------------------------------------------------------------------ listing

    [DatabaseFact]
    public async Task The_previous_drop_is_the_next_pickup()
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);

        Assert.True(await IsOfferedAsync("13:00", Muvattupuzha, Kottayam));
        Assert.Empty(_maps.Calls.Where(c => c.From == Muvattupuzha && c.To == Muvattupuzha));
    }

    [DatabaseTheory]
    [InlineData("13:00", true)]  // 12:00 + 45 min
    [InlineData("12:45", true)]  // exactly on time
    [InlineData("12:44", false)]
    [InlineData("12:15", false)]
    public async Task The_car_must_be_able_to_drive_from_its_drop_to_the_pickup(string pickupTime, bool offered)
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);
        _maps.Set(Muvattupuzha, Kottayam, 45);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Kottayam, Thrissur));
    }

    [DatabaseFact]
    public async Task Without_the_travel_check_the_listing_is_date_based_as_before()
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);

        Assert.False(await IsOfferedAsync("13:00", Kottayam, travelCheck: false));
    }

    [DatabaseFact]
    public async Task The_operational_buffer_is_added_to_the_drive()
    {
        await _connection.ExecuteAsync(
            """
            ALTER FUNCTION dbo.UFN_TaxHiBE_NearbyDropSettings (@VendorId INT) RETURNS TABLE AS RETURN
            (SELECT CAST(6 AS INT) AS WindowHours, CAST(3 AS DECIMAL(5,2)) AS RadiusKm, CAST(30 AS INT) AS TurnaroundMinutes);
            """);
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);
        _maps.Set(Muvattupuzha, Kottayam, 45);

        Assert.False(await IsOfferedAsync("13:00", Kottayam));
        Assert.True(await IsOfferedAsync("13:15", Kottayam));
    }

    [DatabaseTheory]
    [InlineData("00:15", false)] // 23:30 the day before + 120 min = 01:30
    [InlineData("01:30", true)]
    public async Task A_trip_of_the_previous_day_is_checked_too(string pickupTime, bool offered)
    {
        await SeedAsync("20:00", "23:30", Kochi, Thrissur, day: -1);
        _maps.Set(Thrissur, Kottayam, 120);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Kottayam));
    }

    [DatabaseTheory]
    [InlineData("02:30", false)] // the trip runs past midnight to 02:00
    [InlineData("03:00", true)]
    public async Task An_overnight_trip_ends_on_the_next_date(string pickupTime, bool offered)
    {
        await SeedAsync("22:00", "02:00", Kochi, Muvattupuzha, day: -1);
        _maps.Set(Muvattupuzha, Kottayam, 45);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Kottayam));
    }

    [DatabaseTheory]
    [InlineData("14:30", true)]
    [InlineData("14:00", false)]
    public async Task The_latest_of_several_trips_decides_where_the_car_is(string pickupTime, bool offered)
    {
        await SeedAsync("08:00", "10:00", Kochi, Muvattupuzha);
        await SeedAsync("10:30", "12:00", Muvattupuzha, Kottayam);
        _maps.Set(Kottayam, Thrissur, 150);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Thrissur));
        Assert.Equal((Kottayam, Thrissur), Assert.Single(_maps.Calls));
    }

    [DatabaseTheory]
    [InlineData(360, true)]   // ends 15:00 in Kottayam, 150 min to Thrissur: 17:30
    [InlineData(420, false)]  // ends 16:00: 18:30, too late for the 18:00 booking
    public async Task A_later_booking_of_the_same_day_must_stay_possible(int tripMinutes, bool offered)
    {
        await SeedAsync("18:00", "20:00", Thrissur, Kochi);
        _maps.Set(Kottayam, Thrissur, 150);

        Assert.Equal(offered, await IsOfferedAsync("09:00", Muvattupuzha, Kottayam, tripMinutes));
    }

    [DatabaseTheory]
    [InlineData("21:00", true)]   // ends 22:00, 120 min: 00:00
    [InlineData("22:00", false)]  // ends 23:00: 01:00, too late for the 00:30 booking
    public async Task A_booking_early_the_next_day_must_stay_possible(string pickupTime, bool offered)
    {
        await SeedAsync("00:30", "03:00", Kochi, Thrissur, day: 1);
        _maps.Set(Kottayam, Kochi, 120);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Muvattupuzha, Kottayam));
    }

    [DatabaseFact]
    public async Task A_cancelled_trip_of_the_previous_day_is_ignored()
    {
        await SeedAsync("20:00", "23:30", Kochi, Thrissur, day: -1, status: 3);

        Assert.True(await IsOfferedAsync("00:15", Kottayam));
        Assert.Empty(_maps.Calls);
    }

    [DatabaseFact]
    public async Task An_unmeasurable_drive_is_never_assumed()
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha); // the fake has no duration: Google failure

        Assert.False(await IsOfferedAsync("23:00", Kottayam));
    }

    [DatabaseTheory]
    [InlineData("12:00", "05:00", false)] // ended 5 h before a pickup the next day: within the window
    [InlineData("10:00", "05:00", true)]  // further back: date based as before
    public async Task A_previous_day_trip_without_a_drop_location(string minutesBeforeMidnight, string pickupTime, bool offered)
    {
        var end = minutesBeforeMidnight == "12:00" ? "23:59" : "20:00";
        await SeedAsync("18:00", end, Kochi, null, day: -1);

        Assert.Equal(offered, await IsOfferedAsync(pickupTime, Kottayam));
    }

    [DatabaseTheory]
    [InlineData("Oneway")]
    [InlineData("RoundTrip")]
    [InlineData("Airport")]
    [InlineData("Local")]
    [InlineData("MultiCity")]
    public async Task Every_booking_mode_applies_the_same_drive(string mode)
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);
        _maps.Set(Muvattupuzha, Kottayam, 45);

        Assert.True(await IsOfferedAsync("13:00", Kottayam, Thrissur, mode: mode));
        Assert.False(await IsOfferedAsync("12:15", Kottayam, Thrissur, mode: mode));
    }

    // ------------------------------------------------------------------ booking save and payment confirmation

    private static SaveBookingPaymentRequest Booking(string time, Place pickup, Place drop, int minutes = 60) => new()
    {
        ClientRequestId = Guid.NewGuid(), Name = "Test", PhoneNumber = "9876543210", Email = "test@example.com",
        TripType = "Oneway", PickupDateTime = Day.ToDateTime(TimeOnly.Parse(time)),
        ReturnDateTime = Day.ToDateTime(TimeOnly.Parse(time)).AddMinutes(minutes), PickupLocation = "A", DropLocation = "B",
        RouteDetails = new BookingRouteDetailsDto
        {
            PickupLatitude = (double)pickup.Lat, PickupLongitude = (double)pickup.Lng,
            DropLatitude = (double)drop.Lat, DropLongitude = (double)drop.Lng, GoogleDurationMinutes = minutes
        },
        VendorId = Vendor, VehicleId = 48, VehicleDetailsId = Car, VehicleCategoryId = Category, VehicleBrandId = 20, VehicleName = "Test",
        PaymentOption = "FullPay", BaseFare = 1000m, TotalFare = 1000m, PayableNowAmount = 1000m
    };

    private BookingRepository Bookings(SqlConnection? connection = null) =>
        new(connection ?? _connection, new ConfigurationBuilder()
            .AddInMemoryCollection([new("Booking:LockTimeoutMilliseconds", "500")]).Build(), Schedule());

    private async Task<SaveBookingPaymentResponse> SaveAsync(SaveBookingPaymentRequest booking, SqlConnection? connection = null)
    {
        var db = connection ?? _connection;
        var saved = await Bookings(connection).SaveBookingPaymentAsync(
            booking, await db.ExecuteScalarAsync<int>("SELECT MAX(UserId) FROM TaxHiBEBookings WITH (NOLOCK)"),
            new BookingAmounts(1000m, 1000m, 0m), "TEST-" + Guid.NewGuid().ToString("N")[..12], "T" + Guid.NewGuid().ToString("N")[..8]);
        await new BookingRouteRepository(db).SaveRouteDetailsAsync(saved.BookingId, booking.RouteDetails!);
        return saved;
    }

    private static async Task AssertReservedAsync(Task save)
    {
        var error = await Assert.ThrowsAsync<SqlException>(() => save);
        Assert.Equal((50000, (byte)54), (error.Number, error.State));
    }

    [DatabaseFact]
    public async Task Three_bookings_in_sequence_are_saved_for_one_car()
    {
        _maps.Set(Muvattupuzha, Muvattupuzha, 0);
        _maps.Set(Kottayam, Thrissur, 150);

        await SaveAsync(Booking("08:00", Kochi, Muvattupuzha));
        await SaveAsync(Booking("10:00", Muvattupuzha, Kottayam));
        var third = await SaveAsync(Booking("14:00", Kottayam, Thrissur));

        Assert.Equal("Pending", third.BookingStatus);
    }

    [DatabaseFact]
    public async Task A_booking_the_car_cannot_reach_in_time_is_refused_when_saved()
    {
        await SaveAsync(Booking("10:00", Kochi, Muvattupuzha, 120)); // payment pending, within its hold
        _maps.Set(Muvattupuzha, Kottayam, 45);

        await AssertReservedAsync(SaveAsync(Booking("12:15", Kottayam, Thrissur)));
    }

    [DatabaseFact]
    public async Task A_booking_that_would_break_a_later_one_is_refused_when_saved()
    {
        await SaveAsync(Booking("18:00", Thrissur, Kochi));
        _maps.Set(Kottayam, Thrissur, 150);

        await AssertReservedAsync(SaveAsync(Booking("09:00", Muvattupuzha, Kottayam, 420)));
    }

    [DatabaseFact]
    public async Task A_second_customer_waits_while_the_first_is_booking_the_car()
    {
        await SaveAsync(Booking("10:00", Kochi, Muvattupuzha)); // the open test transaction keeps the vehicle lock
        await using var other = new SqlConnection(Environment.GetEnvironmentVariable(DatabaseFactAttribute.Variable));
        await other.OpenAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => Bookings(other).SaveBookingPaymentAsync(
            Booking("10:00", Kochi, Muvattupuzha), 1, new BookingAmounts(1000m, 1000m, 0m), "TEST-OTHER", "TOTHER"));

        Assert.Equal((byte)52, error.State);
    }

    private async Task<string> ConfirmLapsedAsync(long bookingId)
    {
        var order = "order_" + Guid.NewGuid().ToString("N")[..16];
        await _connection.ExecuteAsync(
            """
            UPDATE TaxHiBEBookings SET HoldExpiresAt = DATEADD(MINUTE, -5, GETDATE()) WHERE BookingId = @bookingId;
            UPDATE TaxHiBEBookingPayments SET PaymentGatewayOrderId = @order WHERE BookingId = @bookingId;
            """, new { bookingId, order });

        return (await Bookings().ConfirmGatewayPaymentAsync(order, "pay_TEST", null, null, null, "test")).Outcome;
    }

    [DatabaseFact]
    public async Task A_late_payment_confirms_a_booking_that_still_fits()
    {
        await SeedAsync("10:00", "12:00", Kochi, Muvattupuzha);
        _maps.Set(Muvattupuzha, Kottayam, 45);
        var saved = await SaveAsync(Booking("13:00", Kottayam, Thrissur));

        Assert.Equal("Confirmed", await ConfirmLapsedAsync(saved.BookingId));
    }

    [DatabaseFact]
    public async Task A_late_payment_is_refunded_when_the_car_can_no_longer_make_it()
    {
        var saved = await SaveAsync(Booking("13:00", Kottayam, Thrissur));
        await SeedAsync("10:00", "12:45", Kochi, Muvattupuzha); // added after the hold lapsed
        _maps.Set(Muvattupuzha, Kottayam, 45);

        Assert.Equal("RefundRequired", await ConfirmLapsedAsync(saved.BookingId));
    }

    [DatabaseFact]
    public async Task A_lapsed_pending_booking_does_not_hold_the_next_morning()
    {
        var saved = await SaveAsync(Booking("22:00", Muvattupuzha, Thrissur));
        await _connection.ExecuteAsync("UPDATE TaxHiBEBookings SET HoldExpiresAt = DATEADD(MINUTE, -5, GETDATE()) WHERE BookingId = @BookingId", new { saved.BookingId });

        var drives = await _connection.QueryAsync("EXEC USP_GetScheduleNeighbours @VendorId = @Vendor, @VehicleDetailsId = @Car, @PickupDateTime = @at, @PickupLatitude = 9.5916, @PickupLongitude = 76.5222",
            new { Vendor, Car, at = Day.AddDays(1).ToDateTime(new TimeOnly(0, 15)) });

        Assert.Empty(drives);
    }

    private sealed class FakeMaps : IGoogleMapsService
    {
        private readonly Dictionary<(Place, Place), int> _minutes = [];
        public List<(Place From, Place To)> Calls { get; } = [];

        public void Set(Place from, Place to, int minutes) => _minutes[(from, to)] = minutes;

        public Task<CommonResponse<int>> GetRouteDurationMinutesAsync(double pickupLatitude, double pickupLongitude,
            double dropLatitude, double dropLongitude, CancellationToken cancellationToken = default)
        {
            var route = (new Place((decimal)pickupLatitude, (decimal)pickupLongitude), new Place((decimal)dropLatitude, (decimal)dropLongitude));
            lock (Calls) Calls.Add(route);
            return Task.FromResult(new CommonResponse<int>
            {
                Success = _minutes.TryGetValue(route, out var minutes),
                Data = minutes
            });
        }

        public Task<CommonResponse<decimal>> GetRoadDistanceKmAsync(double a, double b, double c, double d, CancellationToken t = default) => throw new NotSupportedException();
        public Task<CommonResponse<IReadOnlyList<PlaceSuggestionDto>>> AutocompleteAsync(PlaceAutocompleteRequest r, CancellationToken t = default) => throw new NotSupportedException();
        public Task<CommonResponse<PlaceDetailsDto>> GetPlaceDetailsAsync(string id, string? session, CancellationToken t = default) => throw new NotSupportedException();
        public Task<CommonResponse<RouteResultDto>> ComputeRouteAsync(ComputeRouteRequest r, CancellationToken t = default) => throw new NotSupportedException();
    }
}
