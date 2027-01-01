using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Repositories;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

/// <summary>Runs only when TAXHI_TEST_DB holds a connection string to a database with NearbyDropAutoSelection.sql applied.</summary>
public sealed class DatabaseFactAttribute : FactAttribute
{
    public const string Variable = "TAXHI_TEST_DB";

    public DatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to run the database tests.";
    }
}

/// <inheritdoc cref="DatabaseFactAttribute"/>
public sealed class DatabaseTheoryAttribute : TheoryAttribute
{
    public DatabaseTheoryAttribute() => Skip = new DatabaseFactAttribute().Skip;
}

/// <summary>
/// The real procedures against seeded journeys. Everything is inside one transaction that is never committed. Uses vendor 26's category 9 vehicles of the development data, on a date nothing else is booked.
/// </summary>
public sealed class NearbyDropSqlTests : IAsyncLifetime
{
    private const int Vendor = 26, Category = 9, CarA = 115, CarB = 116;
    private const decimal Lat = 10.151800m, Lng = 76.393000m;
    private const decimal NearbyLat = 10.165000m; // about 1.5 km north of the pickup
    private const decimal FarLat = 10.196800m; // about 5 km north
    private static readonly DateOnly Day = new(2027, 3, 10);

    private SqlConnection _connection = null!;
    private SearchRepository _repository = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(DatabaseFactAttribute.Variable);
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        _connection = new SqlConnection(connectionString);
        await _connection.OpenAsync();
        await _connection.ExecuteAsync("BEGIN TRANSACTION;");
        await SetPickupLimitAsync(null);
        _repository = new SearchRepository(_connection, new ConfigurationBuilder().Build());
    }

    public async Task DisposeAsync()
    {
        if (_connection is null) return;
        await _connection.ExecuteAsync("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;");
        await _connection.DisposeAsync();
    }

    /// <summary>A confirmed operator journey of one car, ending at the pickup unless another latitude is given.</summary>
    private Task<int> SeedAsync(int car, string start, string end, decimal dropLat = Lat, DateOnly? date = null) =>
        _connection.ExecuteScalarAsync<int>(
            """
            INSERT INTO VehicleTripMaster (VendorId, FromDate, ToDate, NoOfDays, VehicleCategoryId, VehicleBrandId, VehicleDetailsId,
                                           RegistrationNo, CreatedByUserId, CreatedOn, VehicleTripStatusId)
            SELECT @Vendor, @Date, @Date, 1, @Category, VehicleBrandId, VehicleDetailsId, 'TEST', 1, GETDATE(), 1
            FROM TransportVendorVehilceDetails WHERE VehicleDetailsId = @car;
            DECLARE @Trip INT = SCOPE_IDENTITY();
            INSERT INTO VehicleBookingMaster (VehicleTripMasterId, VehicleTripGuestMasterId, VehicleTripBookStatusId, IsMasterBooking)
            VALUES (@Trip, (SELECT MIN(VehicleTripGuestMasterId) FROM VehicleTripGuestMaster), 1, 1);
            INSERT INTO VehicleBookingDetails (VehicleBookingMasterId, Day, IsNoMovement, JourneyDate, PickUpCity, DropCity,
                                               VehicleTimeTypeId, StartingTime, EndingTime, OrderNo, GoogleDropLat, GoogleDropLng)
            VALUES (SCOPE_IDENTITY(), 1, 0, @Date, 'A', 'B', 1, @start, @end, 1, @dropLat, @Lng);
            SELECT @Trip;
            """,
            new { Vendor, Category, car, start, end, dropLat, Lng, Date = (date ?? Day).ToDateTime(TimeOnly.MinValue) });

    private Task SetPickupLimitAsync(int? km) =>
        _connection.ExecuteAsync("UPDATE TaxhiBEVendorConfig SET MaxPickupDistanceKm = @km WHERE VendorId = @Vendor;", new { km, Vendor });

    private static AvailableCabListingRequestDto Request(string time, IReadOnlyList<NearbyDrop>? drops = null, int? car = null) => new()
    {
        CurrentPage = 1, PageSize = 50, VendorId = Vendor, VehicleType = [Category], VehicleDetailsId = car,
        FromDate = Day, ToDate = Day, PickupTime = TimeOnly.Parse(time), NearbyDrops = drops,
        PickupLatitude = Lat, PickupLongitude = Lng, DropLatitude = 9.989400m, DropLongitude = 76.579000m
    };

    private async Task<PagedResult<AvailableCabListing>> ListAsync(string time, string mode = "Oneway", int? car = null, decimal deadKm = 2m, int overnightDays = 1)
    {
        var request = Request(time, car: car);
        var drops = await _repository.GetNearbyDropsAsync(request);
        foreach (var drop in drops) drop.DeadKm = deadKm;
        return await _repository.GetAvailableCabListingAsync(
            Request(time, drops.Count == 0 ? null : drops, car), 33m,
            new TripContext(mode, 100) { OvernightDays = overnightDays }, [new YardDistance(1, 30m), new YardDistance(2, 28m)]);
    }

    private static AvailableCabListing Card(PagedResult<AvailableCabListing> result) => Assert.Single(result.Items);

    [DatabaseFact]
    public async Task With_no_prior_drop_the_card_is_the_yard_based_one()
    {
        var card = Card(await ListAsync("16:00"));

        Assert.Null(card.AutoSelected);
        Assert.Null(card.EstimatedDeadKmSaved);
        Assert.Equal(30m, card.YardToPickupKm);
    }

    [DatabaseFact]
    public async Task A_drop_5h59m_before_the_pickup_matches() => await AssertGapAsync("10:01", matches: true);

    [DatabaseFact]
    public async Task A_drop_exactly_6h_before_the_pickup_matches() => await AssertGapAsync("10:00", matches: true);

    [DatabaseFact]
    public async Task A_drop_6h01m_before_the_pickup_does_not_match() => await AssertGapAsync("09:59", matches: false);

    private async Task AssertGapAsync(string droppedAt, bool matches)
    {
        await SeedAsync(CarB, "08:00", droppedAt);

        var card = Card(await ListAsync("16:00"));

        Assert.Equal(matches ? true : null, card.AutoSelected);
        if (matches) Assert.Equal(CarB, card.VehicleDetailsId);
    }

    [DatabaseFact]
    public async Task The_auto_selected_car_is_billed_from_the_drop_and_says_why()
    {
        var trip = await SeedAsync(CarB, "08:00", "10:00");
        var yardCard = Card(await ListAsync("18:00")); // 8 h later: yard based

        var card = Card(await ListAsync("11:00"));

        Assert.Equal(CarB, card.VehicleDetailsId);
        Assert.Equal("NEARBY_DROP_WITHIN_6H", card.AutoSelectedReason);
        Assert.Equal(trip, card.ReferenceTripId);
        Assert.Equal(Day.ToDateTime(new TimeOnly(10, 0)), card.PriorDropTime);
        Assert.Equal(2m, card.YardToPickupKm);
        Assert.Equal(28m, card.EstimatedDeadKmSaved);
        Assert.Equal(35m, card.TotalCalculatedKm);
        Assert.True(card.FinalFare <= yardCard.FinalFare);
    }

    [DatabaseFact]
    public async Task A_round_trip_keeps_the_return_leg_to_the_yard()
    {
        await SeedAsync(CarB, "08:00", "10:00");

        var card = Card(await ListAsync("11:00", "RoundTrip"));

        Assert.Equal(2m + 2 * 33m + 30m, card.TotalCalculatedKm);
    }

    [DatabaseFact]
    public async Task A_yard_closer_than_the_drop_is_never_billed_higher()
    {
        await SeedAsync(CarB, "08:00", "10:00");

        var card = Card(await ListAsync("11:00", deadKm: 45m));

        Assert.Equal(30m, card.YardToPickupKm);
        Assert.Equal(0m, card.EstimatedDeadKmSaved);
    }

    [DatabaseFact]
    public async Task A_car_with_an_overlapping_journey_is_excluded()
    {
        await SeedAsync(CarB, "08:00", "10:00");
        await SeedAsync(CarB, "10:30", "13:00", NearbyLat);

        var result = await ListAsync("11:00");

        Assert.NotEqual(CarB, Card(result).VehicleDetailsId);
        Assert.Null(Card(result).AutoSelected);
        Assert.Equal("Unavailable", Card(await ListAsync("11:00", car: CarB)).AvailabilityStatus);
    }

    [DatabaseFact]
    public async Task A_drop_nearby_counts_within_the_radius_and_not_beyond_it()
    {
        await SeedAsync(CarB, "08:00", "10:00", NearbyLat);
        await SeedAsync(CarA, "08:00", "10:00", FarLat);

        var nearby = Card(await ListAsync("11:00", car: CarB));
        var far = Card(await ListAsync("11:00", car: CarA));

        Assert.Equal("Available", nearby.AvailabilityStatus);
        Assert.True(nearby.AutoSelected);
        Assert.Equal("Unavailable", far.AvailabilityStatus);
        Assert.Null(far.AutoSelected);
    }

    [DatabaseFact]
    public async Task Outside_the_window_only_the_same_place_releases_the_car_as_before()
    {
        await SeedAsync(CarA, "07:00", "09:00");
        await SeedAsync(CarB, "07:00", "09:00", NearbyLat);

        var samePlace = Card(await ListAsync("16:00", car: CarA));

        Assert.Equal("Available", samePlace.AvailabilityStatus);
        Assert.Null(samePlace.AutoSelected);
        Assert.Equal("Unavailable", Card(await ListAsync("16:00", car: CarB)).AvailabilityStatus);
    }

    [DatabaseFact]
    public async Task A_car_from_a_nearby_drop_is_shown_even_when_its_yard_is_beyond_the_vendor_limit()
    {
        await SetPickupLimitAsync(5); // both yards are 28-30 km away
        Assert.Empty((await ListAsync("11:00")).Items);

        await SeedAsync(CarB, "08:00", "10:00");

        var card = Card(await ListAsync("11:00"));
        Assert.Equal(CarB, card.VehicleDetailsId);
        Assert.True(card.AutoSelected);
        Assert.Empty((await ListAsync("09:00")).Items); // still on the earlier journey: neither free nor shown
    }

    [DatabaseFact]
    public async Task The_booking_conflict_rule_releases_the_same_trip_as_the_listing()
    {
        var trip = await SeedAsync(CarB, "08:00", "10:00", NearbyLat);
        async Task<IEnumerable<int>> Released(string pickup) => await _connection.QueryAsync<int>(
            "SELECT VehicleTripMasterId FROM dbo.UFN_TaxHiBE_ReleasedTrips(@CarB, @Vendor, CAST(@pickup AS DATETIME2(3)), NULL, @Lat, @Lng)",
            new { CarB, Vendor, Lat, Lng, pickup });

        Assert.Equal([trip], await Released("2027-03-10T11:00:00"));
        Assert.Equal([trip], await Released("2027-03-10T16:00:00"));
        Assert.Empty(await Released("2027-03-10T16:01:00"));
        Assert.Empty(await Released("2027-03-10T09:30:00"));
    }

    [DatabaseFact]
    public async Task The_latest_drop_wins_between_two_matching_cars()
    {
        await SeedAsync(CarA, "07:00", "09:00");
        await SeedAsync(CarB, "08:00", "10:00");

        Assert.Equal(CarB, Card(await ListAsync("11:00")).VehicleDetailsId);
    }

    [DatabaseFact]
    public async Task The_shorter_way_to_the_pickup_breaks_a_tie_on_drop_time()
    {
        await SeedAsync(CarA, "08:00", "10:00");
        await SeedAsync(CarB, "08:00", "10:00");
        var drops = await _repository.GetNearbyDropsAsync(Request("11:00"));
        foreach (var drop in drops) drop.DeadKm = drop.VehicleDetailsId == CarB ? 1m : 4m;

        var result = await _repository.GetAvailableCabListingAsync(
            Request("11:00", drops), 33m, new TripContext("Oneway", 100), [new YardDistance(1, 30m), new YardDistance(2, 28m)]);

        Assert.Equal(CarB, Card(result).VehicleDetailsId);
    }

    [DatabaseFact]
    public async Task A_late_drop_the_previous_evening_matches_an_early_pickup()
    {
        await SeedAsync(CarB, "20:00", "22:00", date: Day.AddDays(-1));

        var card = Card(await ListAsync("02:00"));

        Assert.True(card.AutoSelected);
        Assert.Equal(CarB, card.VehicleDetailsId);
    }

    [DatabaseTheory]
    [InlineData(-2, -1, true, "Oneway", 1, true)]   // ended the day before
    [InlineData(-2, 0, true, "Oneway", 1, false)]   // last day is the trip day
    [InlineData(0, 3, true, "Oneway", 1, false)]    // first day is the trip day
    [InlineData(1, 3, true, "Oneway", 1, true)]     // starts the day after
    [InlineData(1, 3, true, "Oneway", 2, false)]    // the trip arrives the next day, when the car is unavailable
    [InlineData(0, 0, true, "RoundTrip", 1, false)]
    [InlineData(-2, 3, false, "Oneway", 1, true)]   // cancelled entry
    public async Task A_car_marked_unavailable_on_a_trip_day_is_not_listed(
        int fromDay, int toDay, bool active, string mode, int overnightDays, bool listed)
    {
        await SeedAsync(CarB, "08:00", "10:00"); // coming from a nearby drop: must not bring it back
        await _connection.ExecuteAsync(
            """
            INSERT INTO TransportVendorVehicleUnavailability (VendorId, VehicleDetailsId, FromDate, ToDate, ReasonId, IsActive, CreatedOn)
            VALUES (@Vendor, @CarB, @From, @To, 1, @active, GETDATE());
            """,
            new { Vendor, CarB, active, From = Day.AddDays(fromDay).ToDateTime(TimeOnly.MinValue), To = Day.AddDays(toDay).ToDateTime(TimeOnly.MinValue) });

        var result = await ListAsync("11:00", mode, CarB, overnightDays: overnightDays);

        Assert.Equal(listed ? 1 : 0, result.Items.Count);
    }

    [DatabaseFact]
    public async Task An_inactive_car_is_not_listed()
    {
        await _connection.ExecuteAsync("UPDATE TransportVendorVehilceDetails SET IsActive = 0 WHERE VehicleDetailsId = @CarB;", new { CarB });

        Assert.Empty((await ListAsync("11:00", car: CarB)).Items);
    }

    private Task MarkUnavailableAsync(int fromDay, int toDay, bool active = true) =>
        _connection.ExecuteAsync(
            """
            INSERT INTO TransportVendorVehicleUnavailability (VendorId, VehicleDetailsId, FromDate, ToDate, ReasonId, IsActive, CreatedOn)
            VALUES (@Vendor, @CarB, @From, @To, 1, @active, GETDATE());
            """,
            new { Vendor, CarB, active, From = Day.AddDays(fromDay).ToDateTime(TimeOnly.MinValue), To = Day.AddDays(toDay).ToDateTime(TimeOnly.MinValue) });

    private static SaveBookingPaymentRequest Booking(DateTime? arrival = null) => new()
    {
        ClientRequestId = Guid.NewGuid(), Name = "Test", PhoneNumber = "9876543210", Email = "test@example.com",
        TripType = "Oneway", PickupDateTime = Day.ToDateTime(new TimeOnly(11, 0)),
        ReturnDateTime = arrival ?? Day.ToDateTime(new TimeOnly(13, 0)), PickupLocation = "A", DropLocation = "B",
        PickupLatitude = Lat, PickupLongitude = Lng,
        VendorId = Vendor, VehicleId = 48, VehicleDetailsId = CarB, VehicleCategoryId = Category, VehicleBrandId = 20, VehicleName = "Test",
        PaymentOption = "FullPay", BaseFare = 1000m, TotalFare = 1000m, PayableNowAmount = 1000m
    };

    private async Task<SaveBookingPaymentResponse> SaveAsync(SaveBookingPaymentRequest booking) =>
        await new BookingRepository(_connection, new ConfigurationBuilder().Build()).SaveBookingPaymentAsync(
            booking, await _connection.ExecuteScalarAsync<int>("SELECT MAX(UserId) FROM TaxHiBEBookings"),
            new BookingAmounts(1000m, 1000m, 0m), "TEST-" + Guid.NewGuid().ToString("N")[..12], "T" + Guid.NewGuid().ToString("N")[..8]);

    [DatabaseTheory]
    [InlineData(-3, -1, true)] // ended the day before
    [InlineData(1, 3, true)]   // starts the day after
    [InlineData(0, 0, false)]  // cancelled entry
    public async Task A_booking_is_saved_when_the_car_is_not_unavailable_on_its_dates(int fromDay, int toDay, bool active)
    {
        await MarkUnavailableAsync(fromDay, toDay, active);

        Assert.Equal("Pending", (await SaveAsync(Booking())).BookingStatus);
    }

    [DatabaseTheory]
    [InlineData(-3, 0, false)] // last day is the trip day
    [InlineData(0, 3, false)]  // first day is the trip day
    [InlineData(1, 3, true)]   // the trip arrives the next day, when the car is unavailable
    public async Task A_booking_of_an_unavailable_car_is_refused(int fromDay, int toDay, bool overnight)
    {
        await MarkUnavailableAsync(fromDay, toDay);

        var error = await Assert.ThrowsAsync<SqlException>(() =>
            SaveAsync(Booking(overnight ? Day.AddDays(1).ToDateTime(new TimeOnly(2, 0)) : null)));

        Assert.Equal((50000, (byte)53), (error.Number, error.State));
    }

    [DatabaseFact]
    public async Task The_customer_is_told_the_car_is_unavailable()
    {
        await MarkUnavailableAsync(0, 0);

        await AssertRefusedAsync("VEHICLE_UNAVAILABLE", "This vehicle is not available for the selected dates.");
    }

    [DatabaseFact]
    public async Task The_customer_is_told_the_car_is_already_reserved()
    {
        await SeedAsync(CarB, "10:30", "13:00");

        await AssertRefusedAsync("VEHICLE_ALREADY_RESERVED", "This vehicle has already been reserved for the selected date and time.");
    }

    [DatabaseFact]
    public async Task The_customer_is_told_another_customer_is_booking_the_car()
    {
        await using var other = new SqlConnection(Environment.GetEnvironmentVariable(DatabaseFactAttribute.Variable));
        await other.OpenAsync();
        await using var otherBooking = await other.BeginTransactionAsync(); // rolled back on dispose, which frees the lock
        await other.ExecuteAsync("EXEC dbo.USP_AcquireVehicleBookingLock @CarB", new { CarB }, otherBooking);

        await AssertRefusedAsync("BOOKING_LOCK_TIMEOUT", "The vehicle is being booked by another customer right now.");
    }

    [DatabaseFact]
    public async Task The_customer_is_told_to_retry_when_the_car_is_locked_while_a_payment_is_confirmed()
    {
        // A booking whose hold has lapsed: only then does the confirmation need the vehicle lock. It is moved to CarA because this
        // connection still holds CarB's lock from saving it.
        const string orderId = "order_TEST53", paymentId = "pay_TEST53", secret = "test-secret";
        var saved = await SaveAsync(Booking());
        await _connection.ExecuteAsync(
            """
            UPDATE TaxHiBEBookings SET VehicleDetailsId = @CarA, HoldExpiresAt = DATEADD(MINUTE, -5, GETDATE()) WHERE BookingId = @BookingId;
            UPDATE TaxHiBEBookingPayments SET PaymentGatewayOrderId = @orderId WHERE BookingId = @BookingId;
            """, new { CarA, saved.BookingId, orderId });
        var userId = await _connection.ExecuteScalarAsync<int>("SELECT UserId FROM TaxHiBEBookings WHERE BookingId = @BookingId", new { saved.BookingId });

        await using var other = new SqlConnection(Environment.GetEnvironmentVariable(DatabaseFactAttribute.Variable));
        await other.OpenAsync();
        await using var otherBooking = await other.BeginTransactionAsync();
        await other.ExecuteAsync("EXEC dbo.USP_AcquireVehicleBookingLock @CarA", new { CarA }, otherBooking);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("Booking:LockTimeoutMilliseconds", "500"),
            new("Razorpay:KeyId", "rzp_test_abc"), new("Razorpay:KeySecret", secret)]).Build();
        var service = new PaymentService(new HttpClient(), null!, new BookingRepository(_connection, configuration), null!, null!,
            configuration, NullLogger<PaymentService>.Instance);
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{orderId}|{paymentId}"))).ToLowerInvariant();

        var result = await service.VerifyPaymentAsync(new VerifyRazorpayPaymentRequest
        {
            RazorpayOrderId = orderId, RazorpayPaymentId = paymentId, RazorpaySignature = signature
        }, userId);

        Assert.Equal("PAYMENT_LOCK_TIMEOUT", result.ErrorCode);
        Assert.Equal("Your payment is being processed. Please try again in a moment.", result.Message);
    }

    private async Task AssertRefusedAsync(string code, string message)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Booking:LockTimeoutMilliseconds", "500")]).Build();
        var service = new BookingService(new BookingRepository(_connection, configuration), null!, null!, null!, null!, null!, null!,
            configuration, NullLogger<BookingService>.Instance);

        var result = await service.SaveBookingPaymentAsync(Booking(), 1);

        Assert.False(result.Success);
        Assert.Equal(code, result.ErrorCode);
        Assert.StartsWith(message, result.Message);
    }
}
