using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

public interface ISearchRepository
{
    Task<PagedResult<SelectedItems>> GetOutstationLocationsBySearchAsync(
        LocationSearchRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Vehicles whose latest journey ended at / near the pickup shortly before FromDate + PickupTime (DeadKm not yet measured);
    /// only VehicleDetailsId when it is set. Empty without a pickup date and time.
    /// </summary>
    Task<IReadOnlyList<NearbyDrop>> GetNearbyDropsAsync(AvailableCabListingRequestDto request, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NearbyDrop>>([]);

    Task<PagedResult<AvailableCabListing>> GetAvailableCabListingAsync(
        AvailableCabListingRequestDto request,
        decimal km,
        TripContext? trip = null,
        IReadOnlyList<YardDistance>? yardDistances = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Active yards (TransportVendorYard) of one vendor, or of every vendor when <paramref name="vendorId"/> is null. With
    /// <paramref name="onlyYardsWithVehicles"/> only yards that have a location and at least one active vehicle are returned
    /// (pickup lead time).
    /// </summary>
    Task<IReadOnlyList<VendorYard>> GetVendorYardsAsync(int? vendorId, CancellationToken cancellationToken = default, bool onlyYardsWithVehicles = false);

    /// <summary>ReturnTripRatePerc of the vendor (TaxHiBEVendorConfig), or null when the vendor has no config row.</summary>
    Task<decimal?> GetReturnTripRatePercAsync(int vendorId, CancellationToken cancellationToken = default);

    /// <summary>Active airport terminals assigned to the vendor's active vehicles (deduplicated), popular first, searchable and paginated.</summary>
    Task<PagedResult<AirportTerminalItem>> GetAirportTerminalsAsync(
        int vendorId,
        PaginationRequest request,
        CancellationToken cancellationToken = default);
}
