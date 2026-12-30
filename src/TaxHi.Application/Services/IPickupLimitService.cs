namespace TaxHi.Application.Services;

public interface IPickupLimitService
{
    /// <summary>Null when the vehicle's yard is near enough to the pickup or the drop, otherwise (message, error code).</summary>
    Task<(string Message, string Code)?> ValidateAsync(
        int vehicleDetailsId, decimal? pickupLatitude, decimal? pickupLongitude, CancellationToken cancellationToken = default,
        decimal? dropLatitude = null, decimal? dropLongitude = null);
}
