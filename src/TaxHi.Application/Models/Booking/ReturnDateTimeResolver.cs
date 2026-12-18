namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Works out the value passed to USP_SaveBookingPayment @ReturnDateTime (the booking's destination / "to" time) for each trip type,
/// from the route API's driving duration (<c>routeMinutes</c>: the client's RouteDetails duration, else Google's, looked up by the booking service).
/// <list type="bullet">
/// <item>Oneway: arrival at the TO location = pickup + route duration (pickup -> drop).</item>
/// <item>RoundTrip: arrival of the return leg = DropDate at the pickup time of day + route duration (drop -> pickup).</item>
/// <item>MultiCity: the last leg's EndingTime on its date; without one, the last leg's date at the pickup time of day + that leg's route duration.</item>
/// <item>Local: pickup + the selected package's hours (the selected city); without a package, pickup + route duration.</item>
/// <item>Airport: arrival from the pick-up address = pickup + route duration (pickup address -> airport).</item>
/// </list>
/// No duration available = the previous fallback (pickup / sent value). A ReturnDateTime the client sent is kept for every trip type except
/// MultiCity, whose client value is only the pickup time when the last leg has no EndingTime. Wall-clock local time throughout (a
/// UTC-kind pickup is converted to local first); the result is never before the pickup.
/// </summary>
public static class ReturnDateTimeResolver
{
    private const double MaxHours = 24 * 90;
    private const int MaxMinutes = 100000;

    public static DateTime Resolve(SaveBookingPaymentRequest r, decimal? packageHours = null, int? routeMinutes = null)
    {
        var pickup = DateTime.SpecifyKind(RoundTripDays.ToLocalWallClock(r.PickupDateTime), DateTimeKind.Unspecified);
        var minutes = routeMinutes is > 0 and <= MaxMinutes ? routeMinutes : null;
        var mode = TripModes.Normalize(r.TripType);

        DateTime? resolved;
        if (mode == TripModes.MultiCity)
        {
            resolved = MultiCityReturn(r, pickup, minutes) ?? r.ReturnDateTime;
        }
        else if (r.ReturnDateTime is { } sent)
        {
            return sent;
        }
        else
        {
            resolved = mode switch
            {
                TripModes.RoundTrip when r.DropDate is { } drop => Add(drop.ToDateTime(TimeOnly.FromDateTime(pickup)), minutes),
                TripModes.Local when packageHours is > 0 => pickup.AddHours(Math.Min((double)packageHours.Value, MaxHours)),
                TripModes.Local or TripModes.Oneway or TripModes.Airport => Add(pickup, minutes),
                _ => pickup
            };
        }

        var value = resolved ?? pickup;
        return value < pickup ? pickup : value;
    }

    private static DateTime Add(DateTime start, int? minutes) => minutes is { } m ? start.AddMinutes(m) : start;

    private static DateTime? MultiCityReturn(SaveBookingPaymentRequest r, DateTime pickup, int? minutes)
    {
        var last = r.MultiCityLegs?.Where(l => l?.JourneyDate is not null).OrderBy(l => l.OrderNo ?? int.MaxValue).LastOrDefault();
        if (last?.JourneyDate is not { } date)
            return null;
        if (TimeOnly.TryParseExact(last.EndingTime, "HH:mm", out var ending))
            return date.ToDateTime(ending);
        return minutes is null ? null : date.ToDateTime(TimeOnly.FromDateTime(pickup)).AddMinutes(minutes.Value);
    }

    /// <summary>Fills the ReturnDateTime on the request.</summary>
    public static void Apply(SaveBookingPaymentRequest r, decimal? packageHours = null, int? routeMinutes = null) =>
        r.ReturnDateTime = Resolve(r, packageHours, routeMinutes);
}
