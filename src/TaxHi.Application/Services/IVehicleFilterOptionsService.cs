using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

/// <summary>
/// Vehicle type and seating capacity filter options. With a cab listing query (pickup and drop), only the options of the
/// vehicles that query lists are returned; without one, the vendor's full lists are returned as before.
/// </summary>
public interface IVehicleFilterOptionsService
{
    Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(
        int? vendorId,
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(
        int? vendorId,
        AvailableCabListingRequestDto? listingRequest,
        CancellationToken cancellationToken = default);

    /// <summary>Fuel type filter options: the active fuel types of FuelTypeMaster.</summary>
    Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default);
}
