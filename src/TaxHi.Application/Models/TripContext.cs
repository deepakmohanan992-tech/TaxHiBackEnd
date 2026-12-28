namespace TaxHi.Application.Models;

/// <summary>
/// Trip details the API works out itself (the UI sends only the mode, locations and dates):
/// the rate algorithm and, for airport trips, the terminal and whether the customer starts or ends at it.
/// </summary>
public sealed record TripContext(string Mode, int RateAlgorithm, int? AirportTerminalId = null, string? AirportDirection = null)
{
    /// <summary>Calendar days from the pickup date to the final arrival; days beyond the billed dates raise the fare.</summary>
    public int OvernightDays { get; init; } = 1;

    /// <summary>
    /// Days from the pickup date to the arrival date, inclusive. 1 when the duration is unknown; arriving exactly at
    /// midnight does not count as the next day.
    /// </summary>
    public static int CalendarDays(DateTime pickup, int? routeMinutes) =>
        routeMinutes is > 0 and <= 100000 ? DaysUntil(pickup, pickup.AddMinutes(routeMinutes.Value)) : 1;

    /// <summary>Calendar days from the pickup date to the arrival date, inclusive (midnight belongs to the earlier day).</summary>
    public static int DaysUntil(DateTime pickup, DateTime arrival) =>
        Math.Max(1, (arrival.AddTicks(-1).Date - pickup.Date).Days + 1);

    /// <summary>
    /// Arrival of a round trip's return leg, by the rule the booking uses (ReturnDateTimeResolver): it leaves on the return
    /// date at the return time (else the pickup time), but not before the outbound leg, of the same duration, has arrived.
    /// </summary>
    public static DateTime RoundTripArrival(DateTime pickup, DateOnly returnDate, TimeOnly? returnTime, int routeMinutes)
    {
        var departure = returnDate.ToDateTime(returnTime ?? TimeOnly.FromDateTime(pickup));
        var outboundArrival = pickup.AddMinutes(routeMinutes);
        return (departure < outboundArrival ? outboundArrival : departure).AddMinutes(routeMinutes);
    }
}

/// <summary>Outcome of <c>ITripContextService.ResolveAsync</c>: a context, or an error to return as 400.</summary>
public sealed record TripContextResult(TripContext? Context, string? ErrorCode = null, string? ErrorMessage = null)
{
    public bool Succeeded => Context is not null;
}
