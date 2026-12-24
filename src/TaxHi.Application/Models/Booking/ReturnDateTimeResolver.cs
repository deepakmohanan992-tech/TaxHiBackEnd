using System.Globalization;

namespace TaxHi.Application.Models.Booking;

/// <summary>
/// Works out the value passed to USP_SaveBookingPayment @ReturnDateTime (the booking's destination / "to" time) for each trip type,
/// from the route API's driving duration (<c>routeMinutes</c>: the client's RouteDetails duration, else Google's, looked up by the booking service).
/// <list type="bullet">
/// <item>Oneway: arrival at the TO location = pickup + route duration (pickup -> drop).</item>
/// <item>RoundTrip: arrival of the return leg = departure + route duration (drop -> pickup). It departs on DropDate (omitted = the pickup date) at
/// the pickup time of day, but not before the outbound leg (assumed to take the same duration) has arrived.</item>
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
                TripModes.RoundTrip => RoundTripReturn(r.DropDate ?? DateOnly.FromDateTime(pickup), pickup, r.DropTime, minutes),
                TripModes.Local when packageHours is > 0 => pickup.AddHours(Math.Min((double)packageHours.Value, MaxHours)),
                TripModes.Local or TripModes.Oneway or TripModes.Airport => Add(pickup, minutes),
                _ => pickup
            };
        }

        var value = resolved ?? pickup;
        return value < pickup ? pickup : value;
    }

    private static DateTime Add(DateTime start, int? minutes) => minutes is { } m ? start.AddMinutes(m) : start;

    private static DateTime RoundTripReturn(DateOnly drop, DateTime pickup, TimeOnly? dropTime, int? minutes)
    {
        var departure = drop.ToDateTime(dropTime ?? TimeOnly.FromDateTime(pickup));
        var outboundArrival = Add(pickup, minutes);
        return Add(departure < outboundArrival ? outboundArrival : departure, minutes);
    }

    /// <summary>
    /// MultiCity only: gives every leg row its own times. <paramref name="legMinutes"/> holds each leg's driving minutes in OrderNo order
    /// (null = unknown). A leg without an EndingTime ends at its start + duration; a leg without a StartingTime starts at the pickup time of
    /// day, or when the previous leg arrives if that is later. Times the client sent are kept, and a leg of unknown duration keeps no
    /// EndingTime (the procedure then uses @ReturnDateTime). The booking's ReturnDateTime becomes the final leg's arrival.
    /// </summary>
    public static void ApplyMultiCityLegTimes(SaveBookingPaymentRequest r, IReadOnlyList<int?> legMinutes)
    {
        if (TripModes.Normalize(r.TripType) != TripModes.MultiCity || r.MultiCityLegs is not { Count: > 0 } legs
            || legs.Count != legMinutes.Count || legs.Any(l => l?.JourneyDate is null))
            return;

        var pickup = DateTime.SpecifyKind(RoundTripDays.ToLocalWallClock(r.PickupDateTime), DateTimeKind.Unspecified);
        var ordered = legs.Select((leg, i) => (Leg: leg, Order: leg.OrderNo ?? i + 1)).OrderBy(x => x.Order).Select(x => x.Leg).ToList();
        DateTime? previousArrival = null;

        for (var i = 0; i < ordered.Count; i++)
        {
            var leg = ordered[i];
            var date = leg.JourneyDate!.Value;
            var startSent = TimeOnly.TryParseExact(leg.StartingTime, "HH:mm", out var startingTime);
            var start = date.ToDateTime(startSent ? startingTime : TimeOnly.FromDateTime(pickup));
            if (!startSent && previousArrival > start)
            {
                start = previousArrival.Value;
                leg.StartingTime = Clock(start);
            }

            if (TimeOnly.TryParseExact(leg.EndingTime, "HH:mm", out var endingTime))
            {
                var end = date.ToDateTime(endingTime);
                previousArrival = end < start ? end.AddDays(1) : end;
                continue;
            }

            previousArrival = legMinutes[i] is > 0 and <= MaxMinutes ? start.AddMinutes(legMinutes[i]!.Value) : null;
            if (previousArrival is not { } arrival)
                continue;

            leg.EndingTime = Clock(arrival);
            if (i == ordered.Count - 1)
                r.ReturnDateTime = arrival < pickup ? pickup : arrival;
        }
    }

    private static string Clock(DateTime value) => value.ToString("HH:mm", CultureInfo.InvariantCulture);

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
