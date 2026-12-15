using System.Globalization;
using System.Text.Json.Serialization;

namespace TaxHi.Application.Models;

/// <summary>
/// How soon a customer may be picked up: from the matching TaxhiBEPickupRules category when one applies, otherwise from the
/// road distance between the vendor's nearest yard and the pickup location.
/// </summary>
/// <param name="YardToPickupKm">Shortest yard -> pickup road distance, or null when it could not be resolved (never 0).</param>
/// <param name="IsFarPickup">True when the trip is not local (the distance is <see cref="PickupWindowPolicy.FarPickupKm"/> or more, or a non-local rule matched).</param>
/// <param name="EarliestPickupDate">First pickup date that can be chosen (server local date).</param>
/// <param name="EarliestPickupDateTime">
/// Earliest pickup moment. Rule matched, or near pickup: now + the minimum advance hours (not rounded; the client aligns it to
/// its time slots). Far pickup without a rule: midnight at the start of EarliestPickupDate (any time that day is allowed).
/// </param>
/// <param name="ServerNow">The server's current local time the window was calculated from.</param>
/// <param name="MinAdvanceHours">Minimum advance notice in hours; null when the window is a date (far pickup) or unrestricted.</param>
/// <param name="BookingCategory">The TaxhiBEPickupRules category that applied; null when no rule matched.</param>
/// <param name="RuleType">LOCAL_RADIUS, WITHIN_STATE or INTERSTATE; null when no rule matched.</param>
/// <param name="Message">Text the UI can show next to the pickup date / time pickers.</param>
public sealed record PickupWindow(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? YardToPickupKm,
    bool IsFarPickup,
    DateOnly EarliestPickupDate,
    DateTime EarliestPickupDateTime,
    DateTime ServerNow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MinAdvanceHours = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BookingCategory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RuleType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message = null)
{
    /// <summary>True when the window comes from a TaxhiBEPickupRules row (the server then enforces it).</summary>
    [JsonIgnore] public bool IsRuleBased => RuleType is not null;
}

/// <summary>The default pickup lead-time rules, used when no TaxhiBEPickupRules row applies. Pure, so the clock is passed in.</summary>
public static class PickupWindowPolicy
{
    /// <summary>A yard -> pickup distance of exactly this much counts as far (">= 100 km"). Was 150 km.</summary>
    public const decimal FarPickupKm = 100m;

    public static readonly TimeSpan NearLeadTime = TimeSpan.FromHours(6);

    public const int FarLeadDays = 2;

    /// <summary>
    /// Under 100 km: pickup today is allowed from now + 6 hours. 100 km or more: from the date two days after today.
    /// An unresolved distance (null) adds no restriction beyond "not in the past"; the listing already refuses vehicles
    /// that have no usable yard distance.
    /// </summary>
    public static PickupWindow Evaluate(decimal? yardToPickupKm, DateTime now)
    {
        if (yardToPickupKm is { } km && km >= FarPickupKm)
        {
            var date = DateOnly.FromDateTime(now).AddDays(FarLeadDays);
            return new PickupWindow(km, true, date, date.ToDateTime(TimeOnly.MinValue), now,
                Message: $"Pickups {FarPickupKm:0} km or more away are available from {date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}.");
        }

        if (yardToPickupKm is null)
            return new PickupWindow(null, false, DateOnly.FromDateTime(now), now, now);

        var earliest = now.Add(NearLeadTime);
        return new PickupWindow(yardToPickupKm, false, DateOnly.FromDateTime(earliest), earliest, now, (int)NearLeadTime.TotalHours,
            Message: $"Pickup needs at least {NearLeadTime.TotalHours:0} hours' notice.");
    }
}
