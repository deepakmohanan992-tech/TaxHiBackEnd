using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IPickupWindowService
{
    /// <summary>
    /// Earliest pickup date/time for a pickup location, from its road distance to the vendor's nearest active yard
    /// (same Google road-distance mechanism as the cab listing). Needs the pickup coordinates.
    /// </summary>
    Task<PickupWindow> GetPickupWindowAsync(int? vendorId, decimal pickupLatitude, decimal pickupLongitude, CancellationToken cancellationToken = default);

    /// <summary>
    /// Earliest pickup date/time for a whole trip: the matching TaxhiBEPickupRules category (local radius, within the base
    /// state, interstate), or the default distance-based window when no rule applies.
    /// </summary>
    Task<PickupWindow> GetPickupWindowAsync(PickupWindowQuery query, CancellationToken cancellationToken = default);
}
