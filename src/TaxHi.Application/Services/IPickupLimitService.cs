namespace TaxHi.Application.Services;

public interface IPickupLimitService
{
    /// <summary>Null when the vehicle may pick up there, otherwise (message, error code).</summary>
    Task<(string Message, string Code)?> ValidateAsync(
        int vehicleDetailsId, decimal? pickupLatitude, decimal? pickupLongitude, CancellationToken cancellationToken = default);
}
