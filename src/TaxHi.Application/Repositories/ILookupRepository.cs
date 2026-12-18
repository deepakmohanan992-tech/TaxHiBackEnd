using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

public interface ILookupRepository
{
    Task<IReadOnlyList<SelectedItems>> GetVehicleTypesAsync(
        int? vendorId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SelectedItems>> GetSeatingCapacityAsync(
        int? vendorId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Active local packages the vendor offers, ordered by SortOrder.</summary>
    Task<IReadOnlyList<SelectedItems>> GetLocalPackagesAsync(
        int vendorId,
        CancellationToken cancellationToken = default);

    /// <summary>Active vehicle categories among <paramref name="vehicleCategoryIds"/>, with their seating capacity.</summary>
    Task<IReadOnlyList<VehicleCategoryOption>> GetVehicleCategoriesAsync(
        IReadOnlyCollection<int> vehicleCategoryIds,
        CancellationToken cancellationToken = default);

    /// <summary>Active fuel types from dbo.FuelTypeMaster (Id = FuelTypeId, Value = FuelTypeName), by name.</summary>
    Task<IReadOnlyList<SelectedItems>> GetFuelTypesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The vendor from dbo.TransportVendorMaster with its logo file name (dbo.TaxhiBEVendorConfig.LogFileName),
    /// or null when no vendor has this id.
    /// </summary>
    Task<VendorDetails?> GetVendorAsync(int vendorId, CancellationToken cancellationToken = default);
}
