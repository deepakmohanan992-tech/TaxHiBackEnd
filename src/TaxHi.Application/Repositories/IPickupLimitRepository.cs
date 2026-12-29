using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

public interface IPickupLimitRepository
{
    /// <summary>The vehicle vendor's maximum pickup distance and the vehicle's own yard; null when the vendor has no restriction.</summary>
    Task<VehiclePickupLimit?> GetVehiclePickupLimitAsync(int vehicleDetailsId, CancellationToken cancellationToken = default);
}
