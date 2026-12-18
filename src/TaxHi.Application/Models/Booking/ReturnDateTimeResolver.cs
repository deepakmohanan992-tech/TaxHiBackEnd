namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Works out the value passed to USP_SaveBookingPayment @ReturnDateTime (the booking's destination / "to" time) for each trip type.
/// A ReturnDateTime the client sent is always kept (it is validated elsewhere); this only fills it in when it is missing.
/// <list type="bullet">
/// <item>Oneway: arrival at the TO location = pickup + Google route duration (RouteDetails); no route = pickup.</item>
/// <item>RoundTrip: the return leg, on DropDate at the pickup time of day (the TO location is where the return starts); no DropDate = pickup.</item>
/// <item>MultiCity: last leg's date + its EndingTime. NormalizeMultiCity already sets it, so it is left as is.</item>
/// <item>Local: pickup + the selected package's hours; no package = pickup.</item>
/// <item>Airport: arrival from the pick-up address = pickup + route duration; no route = pickup.</item>
/// </list>
/// Wall-clock local time throughout (a UTC-kind pickup is converted to local first); the result is never before the pickup.
/// </summary>
public static class ReturnDateTimeResolver
{
    private const double MaxHours = 24 * 90;

    public static DateTime Resolve(SaveBookingPaymentRequest r, decimal? packageHours = null)
    {
        var pickup = DateTime.SpecifyKind(RoundTripDays.ToLocalWallClock(r.PickupDateTime), DateTimeKind.Unspecified);
        if (r.ReturnDateTime is { } sent)
            return sent;

        var resolved = TripModes.Normalize(r.TripType) switch
        {
            TripModes.RoundTrip when r.DropDate is { } drop => drop.ToDateTime(TimeOnly.FromDateTime(pickup)),
            TripModes.Local when packageHours is > 0 => pickup.AddHours(Math.Min((double)packageHours.Value, MaxHours)),
            TripModes.Oneway or TripModes.Airport when r.RouteDetails is { GoogleDurationMinutes: > 0 and <= 100000 } route
                => pickup.AddMinutes(route.GoogleDurationMinutes),
            _ => pickup
        };
        return resolved < pickup ? pickup : resolved;
    }

    /// <summary>Fills a missing ReturnDateTime on the request.</summary>
    public static void Apply(SaveBookingPaymentRequest r, decimal? packageHours = null) =>
        r.ReturnDateTime = Resolve(r, packageHours);
}
