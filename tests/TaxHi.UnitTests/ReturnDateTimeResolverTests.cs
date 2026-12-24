using TaxHi.Application.Models.Booking;

namespace TaxHi.UnitTests;

public class ReturnDateTimeResolverTests
{
    private static readonly DateTime Pickup = new(2026, 12, 23, 22, 15, 0);

    private static SaveBookingPaymentRequest Req(string type, DateTime? ret = null, DateOnly? drop = null, List<MultiCityBookingLegDto>? legs = null) => new()
    {
        TripType = type, PickupDateTime = Pickup, ReturnDateTime = ret, DropDate = drop, MultiCityLegs = legs
    };

    // One Way: pickup + route duration to the TO location.
    [Fact] public void Oneway_IsPickupPlusRouteDuration() =>
        Assert.Equal(new DateTime(2026, 12, 24, 0, 45, 0), ReturnDateTimeResolver.Resolve(Req("Oneway"), null, 150));
    [Fact] public void Oneway_WithoutRoute_FallsBackToPickup() =>
        Assert.Equal(Pickup, ReturnDateTimeResolver.Resolve(Req("Oneway")));

    // Round Trip: return leg = DropDate at the pickup time of day + the return leg's duration.
    [Fact] public void RoundTrip_IsDropDatePlusReturnLegDuration() =>
        Assert.Equal(new DateTime(2026, 12, 26, 0, 45, 0), ReturnDateTimeResolver.Resolve(Req("RoundTrip", drop: new DateOnly(2026, 12, 25)), null, 150));
    [Fact] public void RoundTrip_WithoutRoute_IsDropDateAtPickupTime() =>
        Assert.Equal(new DateTime(2026, 12, 25, 22, 15, 0), ReturnDateTimeResolver.Resolve(Req("RoundTrip", drop: new DateOnly(2026, 12, 25))));
    [Fact] public void RoundTrip_ChosenDropTime_IsWhenTheReturnLegStarts()
    {
        var r = Req("RoundTrip", drop: new DateOnly(2026, 12, 25));
        r.DropTime = new TimeOnly(9, 0);
        Assert.Equal(new DateTime(2026, 12, 25, 11, 30, 0), ReturnDateTimeResolver.Resolve(r, null, 150));
    }
    [Fact] public void RoundTrip_KeepsAClientSentReturnTime() =>
        Assert.Equal(new DateTime(2026, 12, 25, 9, 0, 0), ReturnDateTimeResolver.Resolve(Req("RoundTrip", ret: new DateTime(2026, 12, 25, 9, 0, 0)), null, 150));

    // Multi City: the last selected leg.
    [Fact] public void MultiCity_UsesTheLastLegEndingTime() =>
        Assert.Equal(new DateTime(2026, 12, 26, 18, 30, 0), ReturnDateTimeResolver.Resolve(
            Req("MultiCity", ret: new DateTime(2026, 12, 26, 22, 15, 0), legs: Legs("18:30")), null, 90));
    [Fact] public void MultiCity_WithoutEndingTime_IsLastLegDatePlusItsDuration() =>
        Assert.Equal(new DateTime(2026, 12, 26, 23, 45, 0), ReturnDateTimeResolver.Resolve(
            Req("MultiCity", ret: new DateTime(2026, 12, 26, 22, 15, 0), legs: Legs(null)), null, 90));
    [Fact] public void MultiCity_WithoutEndingTimeOrRoute_KeepsTheNormalizedValue() =>
        Assert.Equal(new DateTime(2026, 12, 26, 22, 15, 0), ReturnDateTimeResolver.Resolve(
            Req("MultiCity", ret: new DateTime(2026, 12, 26, 22, 15, 0), legs: Legs(null))));

    // Local: the selected package's hours (the city's package), else the route duration.
    [Fact] public void Local_IsPickupPlusPackageHours() =>
        Assert.Equal(new DateTime(2026, 12, 24, 6, 15, 0), ReturnDateTimeResolver.Resolve(Req("Local"), 8m, 30));
    [Fact] public void Local_WithoutPackage_UsesRouteDuration() =>
        Assert.Equal(Pickup.AddMinutes(30), ReturnDateTimeResolver.Resolve(Req("Local"), null, 30));
    [Fact] public void Local_WithoutAnything_FallsBackToPickup() =>
        Assert.Equal(Pickup, ReturnDateTimeResolver.Resolve(Req("Local")));

    // Airport: route from the pick-up address.
    [Fact] public void Airport_IsPickupPlusRouteDuration() =>
        Assert.Equal(Pickup.AddMinutes(45), ReturnDateTimeResolver.Resolve(Req("AirPort"), null, 45));

    [Theory] [InlineData(0)] [InlineData(-5)] [InlineData(100001)] [InlineData(null)]
    public void InvalidDuration_FallsBackToPickup(int? minutes) =>
        Assert.Equal(Pickup, ReturnDateTimeResolver.Resolve(Req("Oneway"), null, minutes));

    [Fact] public void UtcPickup_IsConvertedToLocalWallClock()
    {
        var utc = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        var r = new SaveBookingPaymentRequest { TripType = "Oneway", PickupDateTime = utc };
        Assert.Equal(DateTimeKind.Unspecified, ReturnDateTimeResolver.Resolve(r, null, 60).Kind);
        Assert.Equal(utc.ToLocalTime().AddMinutes(60), ReturnDateTimeResolver.Resolve(r, null, 60));
    }

    private static List<MultiCityBookingLegDto> Legs(string? lastEnding) =>
    [
        new() { OrderNo = 1, JourneyDate = new DateOnly(2026, 12, 23) },
        new() { OrderNo = 2, JourneyDate = new DateOnly(2026, 12, 26), EndingTime = lastEnding }
    ];
}
