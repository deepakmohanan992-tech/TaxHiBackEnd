using System.Text.Json.Serialization;

namespace TaxHi.Application.Models;

/// <summary>
/// How soon a customer may be picked up, from the road distance between the vendor's nearest yard and the pickup location.
/// </summary>
/// <param name="YardToPickupKm">Shortest yard -> pickup road distance, or null when it could not be resolved (never 0).</param>
/// <param name="IsFarPickup">True when the distance is <see cref="PickupWindowPolicy.FarPickupKm"/> or more.</param>
/// <param name="EarliestPickupDate">First pickup date that can be chosen (server local date).</param>
/// <param name="EarliestPickupDateTime">
/// Earliest pickup moment. Near pickups: now + 6 hours (not rounded; the client aligns it to its time slots).
/// Far pickups: midnight at the start of EarliestPickupDate (any time that day is allowed).
/// </param>
/// <param name="ServerNow">The server's current local time the window was calculated from.</param>
public sealed record PickupWindow(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? YardToPickupKm,
    bool IsFarPickup,
    DateOnly EarliestPickupDate,
    DateTime EarliestPickupDateTime,
    DateTime ServerNow);

/// <summary>The pickup lead-time rules. Pure, so the clock is passed in.</summary>
public static class PickupWindowPolicy
{
    /// <summary>A yard -> pickup distance of exactly this much counts as far (">= 150 km").</summary>
    public const decimal FarPickupKm = 150m;

    public static readonly TimeSpan NearLeadTime = TimeSpan.FromHours(6);

    public const int FarLeadDays = 2;

    /// <summary>
    /// Under 150 km: pickup today is allowed from now + 6 hours. 150 km or more: from the date two days after today.
    /// An unresolved distance (null) adds no restriction beyond "not in the past"; the listing already refuses vehicles
    /// that have no usable yard distance.
    /// </summary>
    public static PickupWindow Evaluate(decimal? yardToPickupKm, DateTime now)
    {
        if (yardToPickupKm is { } km && km >= FarPickupKm)
        {
            var date = DateOnly.FromDateTime(now).AddDays(FarLeadDays);
            return new PickupWindow(km, true, date, date.ToDateTime(TimeOnly.MinValue), now);
        }

        var earliest = yardToPickupKm is null ? now : now.Add(NearLeadTime);
        return new PickupWindow(yardToPickupKm, false, DateOnly.FromDateTime(earliest), earliest, now);
    }
}
