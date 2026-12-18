using TaxHi.Application.Models.Booking;
using TaxHi.Application.Models.Maps;

namespace TaxHi.UnitTests;

public class ReturnDateTimeResolverTests
{
    private static readonly DateTime Pickup = new(2026, 12, 23, 22, 15, 0);

    private static SaveBookingPaymentRequest Req(string type, DateTime? ret = null, DateOnly? drop = null, int? routeMinutes = null) => new()
    {
        TripType = type,
        PickupDateTime = Pickup,
        ReturnDateTime = ret,
        DropDate = drop,
        RouteDetails = routeMinutes is { } m ? new BookingRouteDetailsDto { GoogleDurationMinutes = m } : null
    };

    [Fact] public void Oneway_IsPickupPlusRouteDuration() =>
        Assert.Equal(new DateTime(2026, 12, 24, 0, 45, 0), ReturnDateTimeResolver.Resolve(Req("Oneway", routeMinutes: 150)));

    [Fact] public void Oneway_WithoutRoute_FallsBackToPickup() =>
        Assert.Equal(Pickup, ReturnDateTimeResolver.Resolve(Req("Oneway")));

    [Fact] public void RoundTrip_IsDropDateAtPickupTimeOfDay() =>
        Assert.Equal(new DateTime(2026, 12, 25, 22, 15, 0), ReturnDateTimeResolver.Resolve(Req("RoundTrip", drop: new DateOnly(2026, 12, 25))));

    [Fact] public void RoundTrip_KeepsAClientSentReturnTime() =>
        Assert.Equal(new DateTime(2026, 12, 25, 9, 0, 0), ReturnDateTimeResolver.Resolve(Req("RoundTrip", ret: new DateTime(2026, 12, 25, 9, 0, 0), drop: new DateOnly(2026, 12, 25))));

    [Fact] public void MultiCity_KeepsTheLastLegTimeSetByNormalize()
    {
        var r = Req("MultiCity", ret: new DateTime(2026, 12, 26, 18, 30, 0));
        Assert.Equal(new DateTime(2026, 12, 26, 18, 30, 0), ReturnDateTimeResolver.Resolve(r));
    }

    [Fact] public void Local_IsPickupPlusPackageHours() =>
        Assert.Equal(new DateTime(2026, 12, 24, 6, 15, 0), ReturnDateTimeResolver.Resolve(Req("Local"), 8m));

    [Fact] public void Local_WithoutPackage_FallsBackToPickup() =>
        Assert.Equal(Pickup, ReturnDateTimeResolver.Resolve(Req("Local")));

    [Fact] public void Airport_IsPickupPlusRouteDuration() =>
        Assert.Equal(Pickup.AddMinutes(45), ReturnDateTimeResolver.Resolve(Req("AirPort", routeMinutes: 45)));

    [Fact] public void UtcPickup_IsConvertedToLocalWallClock()
    {
        var utc = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
        var r = new SaveBookingPaymentRequest { TripType = "Oneway", PickupDateTime = utc };
        Assert.Equal(DateTimeKind.Unspecified, ReturnDateTimeResolver.Resolve(r).Kind);
        Assert.Equal(utc.ToLocalTime(), ReturnDateTimeResolver.Resolve(r));
    }
}
