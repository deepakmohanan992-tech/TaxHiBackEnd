using System.Globalization;
using System.Text;

namespace TaxHi.Application.Models;

/// <summary>TaxhiBEPickupRules.RuleTypeId.</summary>
public enum PickupRuleTypeId
{
    /// <summary>Pickup and drop within RadiusKm of the vendor's nearest yard, all in the state (e.g. Kerala local, 6 h).</summary>
    LocalPickupsAndDrops = 1,
    /// <summary>Every location in the state and the trip goes beyond RadiusKm (e.g. outstation within Kerala, 24 h).</summary>
    OutstationWithinState = 2,
    /// <summary>Any location of the trip is in the state (e.g. Tamil Nadu / Karnataka, 72 h).</summary>
    Interstate = 3
}

/// <summary>
/// One active row of TaxhiBEPickupRules joined to its TaxhiBEStatesForBookingEngine row (which supplies the vendor and state name).
/// RuleType and BookingCategory are not stored; they are derived from RuleTypeId and the state name.
/// </summary>
public sealed class PickupRule
{
    public int PickupRuleId { get; set; }
    /// <summary>TaxhiBEStatesForBookingEngineId of the state the rule belongs to.</summary>
    public int StateId { get; set; }
    public string StateName { get; set; } = string.Empty;
    public int RuleTypeId { get; set; }
    /// <summary>Local / outstation boundary for rule types 1 and 2; null means <see cref="PickupRuleEvaluator.DefaultRadiusKm"/>.</summary>
    public decimal? RadiusKm { get; set; }
    public int MinAdvanceHours { get; set; }
    public bool IsActive { get; set; } = true;

    public string RuleType => (PickupRuleTypeId)RuleTypeId switch
    {
        PickupRuleTypeId.LocalPickupsAndDrops => PickupRuleTypes.LocalRadius,
        PickupRuleTypeId.OutstationWithinState => PickupRuleTypes.WithinState,
        PickupRuleTypeId.Interstate => PickupRuleTypes.Interstate,
        _ => string.Empty
    };

    public string BookingCategory => (PickupRuleTypeId)RuleTypeId switch
    {
        PickupRuleTypeId.LocalPickupsAndDrops => $"{StateName} local pickups and drops",
        PickupRuleTypeId.OutstationWithinState => $"Outstation trips within {StateName}",
        PickupRuleTypeId.Interstate => $"Interstate trips - {StateName}",
        _ => StateName
    };
}

/// <summary>Text codes of the rule types, as returned to the UI.</summary>
public static class PickupRuleTypes
{
    public const string LocalRadius = "LOCAL_RADIUS";
    public const string WithinState = "WITHIN_STATE";
    public const string Interstate = "INTERSTATE";
}

/// <summary>A trip whose pickup window is wanted: the pickup, plus the drop and any waypoints (none for a local rental).</summary>
public sealed record PickupWindowQuery(int? VendorId, LocationToValidate Pickup, IReadOnlyList<LocationToValidate> OtherLocations);

/// <summary>What is known about a trip when its pickup rule is chosen. Null distance or state = could not be resolved.</summary>
/// <param name="YardToPickupKm">Road km from the vendor's nearest yard to the pickup.</param>
/// <param name="HasOtherLocations">True when the trip has a drop and/or waypoints (false for a local rental with no drop).</param>
/// <param name="YardToFarthestOtherKm">Largest road km from the nearest yard to the drop / any waypoint; null when unknown or not measured.</param>
/// <param name="PickupState">State (administrative_area_level_1) of the pickup.</param>
/// <param name="OtherStates">State of the drop and each waypoint, in trip order (null entries = unknown).</param>
public sealed record PickupTripFacts(
    decimal? YardToPickupKm,
    bool HasOtherLocations,
    decimal? YardToFarthestOtherKm,
    string? PickupState,
    IReadOnlyList<string?> OtherStates);

/// <summary>Chooses the pickup rule for a trip and turns it into a pickup window. Pure, so the clock is passed in.</summary>
public static class PickupRuleEvaluator
{
    /// <summary>Local / outstation boundary when a rule has no RadiusKm.</summary>
    public const decimal DefaultRadiusKm = 100m;

    /// <summary>
    /// Order: Interstate (any location in the rule's state; largest MinAdvanceHours wins), then Local (pickup and every other
    /// location within the radius, all in the rule's state), then Outstation within the state (all locations in the state and the
    /// trip NOT within the radius). No active rules, or no match: the existing <see cref="PickupWindowPolicy"/> window.
    /// </summary>
    public static PickupWindow Evaluate(IReadOnlyList<PickupRule> rules, PickupTripFacts facts, DateTime now)
    {
        var rule = Match(rules, facts);
        if (rule is null) return PickupWindowPolicy.Evaluate(facts.YardToPickupKm, now);

        var earliest = now.AddHours(rule.MinAdvanceHours);
        return new PickupWindow(
            facts.YardToPickupKm,
            rule.RuleTypeId != (int)PickupRuleTypeId.LocalPickupsAndDrops,
            DateOnly.FromDateTime(earliest),
            earliest,
            now,
            rule.MinAdvanceHours,
            rule.BookingCategory,
            rule.RuleType,
            $"{rule.BookingCategory} need at least {rule.MinAdvanceHours} hours' notice. The earliest pickup is {earliest.ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture)}.");
    }

    public static PickupRule? Match(IReadOnlyList<PickupRule> rules, PickupTripFacts facts)
    {
        var active = rules.Where(r => r.IsActive && r.MinAdvanceHours >= 0 && !string.IsNullOrWhiteSpace(r.StateName)).ToList();
        if (active.Count == 0) return null;

        var knownStates = new[] { facts.PickupState }.Concat(facts.OtherStates)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Normalize(s)).ToList();
        var allStatesKnown = facts.PickupState is not null && facts.OtherStates.All(s => s is not null);
        bool AllIn(PickupRule r) => knownStates.All(s => s == Normalize(r.StateName));

        var interstate = active
            .Where(r => r.RuleTypeId == (int)PickupRuleTypeId.Interstate && knownStates.Contains(Normalize(r.StateName)))
            .OrderByDescending(r => r.MinAdvanceHours)
            .FirstOrDefault();
        if (interstate is not null) return interstate;

        var local = active
            .Where(r => r.RuleTypeId == (int)PickupRuleTypeId.LocalPickupsAndDrops && AllIn(r) && IsWithinRadius(facts, RadiusOf(r, active)))
            .OrderBy(r => RadiusOf(r, active))
            .FirstOrDefault();
        if (local is not null) return local;

        // Outstation within the state: everything in the state, and the trip is not a local one (beyond the radius, or unmeasurable).
        return active
            .Where(r => r.RuleTypeId == (int)PickupRuleTypeId.OutstationWithinState && allStatesKnown && AllIn(r)
                && !IsWithinRadius(facts, RadiusOf(r, active))
                && IsWithinOuterLimit(facts, OuterLimitOf(r, active)))
            .OrderByDescending(r => r.MinAdvanceHours)
            .FirstOrDefault();
    }

    /// <summary>
    /// The local / outstation boundary that applies to a rule. The state's Local rule owns that boundary, so an Outstation rule
    /// (whose own RadiusKm may be a larger figure such as 500) is measured against the Local rule's radius; without an active
    /// Local rule with a radius, a rule uses its own RadiusKm, else the RadiusKm of the other of the pair on the same state,
    /// else <see cref="DefaultRadiusKm"/> (100 km). Interstate rules have no radius (RadiusKm is null) and never use one.
    /// </summary>
    public static decimal RadiusOf(PickupRule rule, IReadOnlyList<PickupRule> rules) =>
        rule.RuleTypeId == (int)PickupRuleTypeId.OutstationWithinState
            && rules.FirstOrDefault(r => r.StateId == rule.StateId && r.RuleTypeId == (int)PickupRuleTypeId.LocalPickupsAndDrops && r.RadiusKm is > 0) is { } local
            ? local.RadiusKm!.Value
        : rule.RadiusKm is > 0 ? rule.RadiusKm.Value
        : rules.Where(r => r.StateId == rule.StateId && r.RadiusKm is > 0
                && r.RuleTypeId is (int)PickupRuleTypeId.LocalPickupsAndDrops or (int)PickupRuleTypeId.OutstationWithinState)
            .Select(r => r.RadiusKm!.Value).DefaultIfEmpty(DefaultRadiusKm).Min();

    /// <summary>
    /// Farthest distance an Outstation rule covers: its own RadiusKm when the state also has an active Local rule with a radius
    /// (that rule owns the local / outstation boundary, so the Outstation radius is the outer limit). Null = no limit: a rule
    /// with no RadiusKm, or one that is itself the boundary because the state has no Local rule.
    /// </summary>
    public static decimal? OuterLimitOf(PickupRule rule, IReadOnlyList<PickupRule> rules) =>
        rule.RuleTypeId == (int)PickupRuleTypeId.OutstationWithinState
            && rule.RadiusKm is > 0
            && rules.Any(r => r.StateId == rule.StateId && r.RuleTypeId == (int)PickupRuleTypeId.LocalPickupsAndDrops && r.RadiusKm is > 0)
            ? rule.RadiusKm
            : null;

    /// <summary>
    /// False when the pickup, or the drop / a waypoint, is measured and beyond <paramref name="limitKm"/>: the Outstation rule
    /// does not cover that trip and the default pickup window applies. Unmeasured distances (null) cannot disprove it.
    /// </summary>
    public static bool IsWithinOuterLimit(PickupTripFacts facts, decimal? limitKm) =>
        limitKm is not { } limit
        || ((facts.YardToPickupKm is not { } pickupKm || pickupKm <= limit)
            && (!facts.HasOtherLocations || facts.YardToFarthestOtherKm is not { } otherKm || otherKm <= limit));

    /// <summary>Pickup and every other location measured and within <paramref name="radiusKm"/> of the nearest yard.</summary>
    public static bool IsWithinRadius(PickupTripFacts facts, decimal radiusKm) =>
        facts.YardToPickupKm is { } pickupKm && pickupKm <= radiusKm
        && (!facts.HasOtherLocations || facts.YardToFarthestOtherKm is { } otherKm && otherKm <= radiusKm);

    /// <summary>Case-, accent- and spacing-insensitive form used to compare state names.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsWhiteSpace(c) ? ' ' : char.ToLowerInvariant(c));
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
