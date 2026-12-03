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

    /// <summary>The vendor from dbo.TransportVendorMaster, or null when no vendor has this id.</summary>
    Task<VendorDetails?> GetVendorNameAsync(int vendorId, CancellationToken cancellationToken = default);
}
