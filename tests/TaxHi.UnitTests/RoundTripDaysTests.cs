using TaxHi.Application.Models.Booking;
using TaxHi.Infrastructure.Services;

namespace TaxHi.UnitTests;

public class RoundTripDaysTests
{
    private static readonly DateTime Pickup = new(2026, 12, 10, 9, 0, 0);

    [Theory]
    [InlineData(2026, 12, 12, 2)]   // 10th -> 12th: outbound + return
    [InlineData(2026, 12, 11, 2)]
    [InlineData(2026, 12, 10, 2)]   // same day: outbound + return
    [InlineData(2027, 1, 2, 23)]    // across a year boundary
    public void Count_IsCalendarDayDifference_ExclusiveOfEnd_MinOne(int y, int m, int d, int expected) =>
        Assert.Equal(expected, RoundTripDays.Count(Pickup, new DateOnly(y, m, d), null));

    [Fact]
    public void Count_IgnoresTimeOfDay()
    {
        // 23:30 -> 00:15 next morning is one calendar day; 06:00 -> 22:00 the same day is one row.
        Assert.Equal(2, RoundTripDays.Count(new DateTime(2026, 12, 10, 23, 30, 0), null, new DateTime(2026, 12, 11, 0, 15, 0)));
        Assert.Equal(2, RoundTripDays.Count(new DateTime(2026, 12, 10, 6, 0, 0), null, new DateTime(2026, 12, 10, 22, 0, 0)));
    }

    [Fact]
    public void Count_FallsBackToReturnDateTime_WhenNoDropDate() =>
        Assert.Equal(3, RoundTripDays.Count(Pickup, null, new DateTime(2026, 12, 13, 1, 0, 0)));

    private static SaveBookingPaymentRequest Req(DateTime? ret, DateOnly? drop) =>
        new() { TripType = "RoundTrip", PickupDateTime = Pickup, ReturnDateTime = ret, DropDate = drop };

    [Fact]
    public void Validate_AcceptsConsistentDates() =>
        Assert.Null(BookingService.ValidateRoundTrip(Req(new DateTime(2026, 12, 12, 18, 0, 0), new DateOnly(2026, 12, 12))));

    [Fact]
    public void Validate_RejectsReturnBeforePickup() =>
        Assert.Equal("INVALID_RETURN_DATETIME", BookingService.ValidateRoundTrip(Req(Pickup.AddHours(-1), null))?.Code);

    [Fact]
    public void Validate_RejectsDropDateThatIsNotTheReturnDate() =>
        Assert.Equal("INVALID_DROP_DATE", BookingService.ValidateRoundTrip(Req(new DateTime(2026, 12, 12, 18, 0, 0), new DateOnly(2026, 12, 14)))?.Code);

    [Theory]
    [InlineData(8, 59, false)] // same day, before the pickup time
    [InlineData(9, 0, true)]   // same day, at the pickup time
    [InlineData(18, 30, true)]
    public void Validate_SameDayDropTime_MustNotPrecedePickupTime(int hour, int minute, bool valid)
    {
        var r = Req(null, DateOnly.FromDateTime(Pickup));
        r.DropTime = new TimeOnly(hour, minute);
        Assert.Equal(valid ? null : "INVALID_DROP_TIME", BookingService.ValidateRoundTrip(r)?.Code);
    }

    [Fact]
    public void Validate_LaterDayDropTime_MayBeEarlierThanPickupTime()
    {
        var r = Req(null, new DateOnly(2026, 12, 12));
        r.DropTime = new TimeOnly(6, 0);
        Assert.Null(BookingService.ValidateRoundTrip(r));
    }

    [Fact]
    public void Validate_RejectsTripsLongerThanMax() =>
        Assert.Equal("ROUNDTRIP_TOO_LONG", BookingService.ValidateRoundTrip(Req(Pickup.AddDays(RoundTripDays.MaxDays + 1), null))?.Code);
}
