using TaxHi.Application.Models;
using TaxHi.Application.Services;

namespace TaxHi.Infrastructure.Services;

/// <summary>
/// Pickup lead time. With active TaxhiBEPickupRules the trip's category (local radius / within state / interstate) decides the
/// minimum advance hours; without them, or when none matches, the existing distance-based window applies unchanged.
/// </summary>
public sealed class PickupWindowService(
    IYardDistanceService yardDistanceService,
    IPickupRuleService? ruleService = null,
    IBookingEngineStateService? stateService = null,
    TimeProvider? clock = null) : IPickupWindowService
{
    private DateTime Now => (clock ?? TimeProvider.System).GetLocalNow().DateTime;

    public Task<PickupWindow> GetPickupWindowAsync(
        int? vendorId, decimal pickupLatitude, decimal pickupLongitude, CancellationToken cancellationToken = default) =>
        GetPickupWindowAsync(new PickupWindowQuery(vendorId, new LocationToValidate(null, pickupLatitude, pickupLongitude, "The pickup location"), []), cancellationToken);

    public async Task<PickupWindow> GetPickupWindowAsync(PickupWindowQuery query, CancellationToken cancellationToken = default)
    {
        var now = Now;
        var pickupKm = await NearestYardKmAsync(query.VendorId, query.Pickup.Latitude, query.Pickup.Longitude, cancellationToken);

        var rules = ruleService is null ? [] : await ruleService.GetActiveRulesAsync(query.VendorId, cancellationToken);
        if (rules.Count == 0) return PickupWindowPolicy.Evaluate(pickupKm, now);

        // States are needed only by rules that name one.
        string? pickupState = null;
        var otherStates = new List<string?>();
        if (stateService is not null && rules.Any(r => !string.IsNullOrWhiteSpace(r.StateName)))
        {
            pickupState = await stateService.ResolveStateAsync(query.VendorId, query.Pickup.PlaceId, query.Pickup.Latitude, query.Pickup.Longitude, cancellationToken);
            foreach (var location in query.OtherLocations)
                otherStates.Add(await stateService.ResolveStateAsync(query.VendorId, location.PlaceId, location.Latitude, location.Longitude, cancellationToken));
        }
        else
        {
            otherStates.AddRange(query.OtherLocations.Select(_ => (string?)null));
        }

        // Drop / waypoint distances decide local (within the radius, e.g. 100 km) vs outstation; they are measured only while
        // the pickup itself is inside the largest radius (otherwise the trip is already outstation).
        decimal? farthestOtherKm = null;
        decimal? maxRadius = rules
            .Where(r => r.RuleTypeId is (int)PickupRuleTypeId.LocalPickupsAndDrops or (int)PickupRuleTypeId.OutstationWithinState)
            .Select(r => (decimal?)Math.Max(PickupRuleEvaluator.RadiusOf(r, rules), PickupRuleEvaluator.OuterLimitOf(r, rules) ?? 0))
            .Max();
        if (query.OtherLocations.Count > 0 && maxRadius is { } radius && pickupKm is { } km && km <= radius)
        {
            foreach (var location in query.OtherLocations)
            {
                var otherKm = await NearestYardKmAsync(query.VendorId, location.Latitude, location.Longitude, cancellationToken);
                if (otherKm is null) { farthestOtherKm = null; break; }
                farthestOtherKm = Math.Max(farthestOtherKm ?? 0, otherKm.Value);
                if (farthestOtherKm > radius) break; // already outside every local radius
            }
        }

        var facts = new PickupTripFacts(pickupKm, query.OtherLocations.Count > 0, farthestOtherKm, pickupState, otherStates);
        return PickupRuleEvaluator.Evaluate(rules, facts, now);
    }

    private async Task<decimal?> NearestYardKmAsync(int? vendorId, decimal? latitude, decimal? longitude, CancellationToken cancellationToken)
    {
        if (latitude is null || longitude is null) return null;

        var request = new AvailableCabListingRequestDto
        {
            VendorId = vendorId,
            PickupLatitude = latitude,
            PickupLongitude = longitude
        };

        // RoundTrip never measures the drop -> yard leg, so only the yard -> location distance is looked up. Only yards with a
        // location and at least one active vehicle count; vehicles without a yard location are left out of the lead time.
        var distances = await yardDistanceService.GetVehicleYardDistancesAsync(request, new TripContext(TripModes.RoundTrip, 0), cancellationToken);
        return distances.Where(d => d.ToPickupKm is not null).Select(d => d.ToPickupKm).Min();
    }
}
