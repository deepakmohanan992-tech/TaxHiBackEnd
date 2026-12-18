using System.Globalization;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;

namespace TaxHi.Infrastructure.Template;

/// <summary>
/// Day-wise itinerary and summary of a MultiCity booking for the vendor / guest emails and the vendor WhatsApp message.
/// Every member is a no-op (null / empty) for any other trip type, so those messages are unchanged.
/// </summary>
public static class MultiCityItinerary
{
    public static bool IsMultiCity(BookingConfirmationEmailDto d) => TripModes.Normalize(d.TripType) == TripModes.MultiCity;

    /// <summary>"04/dec/2026" - day / lower-case month / year, culture independent.</summary>
    public static string FormatDate(DateOnly date) => date.ToString("dd/MMM/yyyy", CultureInfo.InvariantCulture).ToLowerInvariant();

    /// <summary>Pickup date to the last leg's date ("04/dec/2026 to 06/dec/2026"); a single date when both are the same; null if unknown.</summary>
    public static string? TravelDates(BookingConfirmationEmailDto d)
    {
        var start = d.PickupDateTime is { } p ? DateOnly.FromDateTime(p) : d.Legs?.FirstOrDefault(l => l.PickupDate.HasValue)?.PickupDate;
        if (start is null) return null;
        var end = d.Legs?.LastOrDefault(l => l.PickupDate.HasValue)?.PickupDate;
        if (end is null || end.Value <= start.Value) return FormatDate(start.Value);
        return $"{FormatDate(start.Value)} to {FormatDate(end.Value)}";
    }

    /// <summary>Origin: first leg pickup, else the booking's pickup location / city.</summary>
    public static string? Origin(BookingConfirmationEmailDto d) =>
        First(d.Legs?.FirstOrDefault()?.PickupCity, d.PickupCity, d.PickupLocation);

    /// <summary>Final destination: last leg drop-off, else the booking's drop city / location.</summary>
    public static string? Destination(BookingConfirmationEmailDto d) =>
        First(d.Legs?.LastOrDefault()?.DropoffCity, d.DropLocation, d.DropCity);

    /// <summary>One entry per calendar day from the first to the last leg date: that day's legs, or a stay in the last drop-off city.</summary>
    public static IReadOnlyList<(string Day, string Plan)> Days(BookingConfirmationEmailDto d) => Days(d.Legs, d.PickupDateTime, Origin(d));

    /// <summary>The same day-wise itinerary from stored legs (used by the invoice PDF).</summary>
    public static IReadOnlyList<(string Day, string Plan)> Days(IReadOnlyList<MultiCityLegDto>? storedLegs, DateTime? pickupDateTime, string? origin)
    {
        var legs = storedLegs?.Where(l => l is not null).ToList() ?? [];
        if (legs.Count == 0) return [];

        var start = pickupDateTime is { } p ? DateOnly.FromDateTime(p) : legs[0].PickupDate ?? DateOnly.MinValue;
        var firstDate = legs[0].PickupDate ?? start;
        var dates = legs.Select((l, i) => l.PickupDate ?? (i == 0 ? firstDate : legs[i - 1].PickupDate ?? firstDate)).ToList();
        var end = dates.Max();
        if (end < start) end = start;

        var result = new List<(string, string)>();
        var current = origin;
        var n = 0;
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            n++;
            var todays = legs.Where((_, i) => dates[i] == day).ToList();
            string plan;
            if (todays.Count == 0)
                plan = $"Stay in {current ?? "-"}";
            else
            {
                plan = string.Join(", ", todays.Select(l => $"{Or(l.PickupCity)} → {Or(l.DropoffCity)}"));
                current = todays[^1].DropoffCity ?? current;
            }
            result.Add(($"Day {n} ({FormatDate(day)})", plan));
        }
        return result;
    }

    private static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "-" : v.Trim();
    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
