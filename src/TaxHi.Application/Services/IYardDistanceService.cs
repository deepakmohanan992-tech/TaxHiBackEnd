using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IYardDistanceService
{
    /// <summary>
    /// Road distance of every active yard of the searched vendor(s) to the pickup location only (the drop is never measured).
    /// Uses the same Google road-distance mechanism as the customer journey. A distance that cannot be resolved
    /// (yard without coordinates, invalid coordinates) comes back as null, never 0.
    /// </summary>
    Task<IReadOnlyList<YardDistance>> GetYardDistancesAsync(
        AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="GetYardDistancesAsync"/>, but only for yards that have a location and at least one active vehicle,
    /// so vehicles without a yard location never decide the pickup lead time.
    /// </summary>
    Task<IReadOnlyList<YardDistance>> GetVehicleYardDistancesAsync(
        AvailableCabListingRequestDto request, TripContext trip, CancellationToken cancellationToken = default) =>
        GetYardDistancesAsync(request, trip, cancellationToken);

    /// <summary>
    /// For a listing without a trip mode (Local), which needs yard distances only for a vendor's maximum pickup distance:
    /// the yard -> pickup distances of the yards with vehicles of restricted vendors, or null (nothing measured) when none
    /// of the searched vendors has a restriction.
    /// </summary>
    Task<IReadOnlyList<YardDistance>?> GetPickupLimitDistancesAsync(
        AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<YardDistance>?>(null);
}
