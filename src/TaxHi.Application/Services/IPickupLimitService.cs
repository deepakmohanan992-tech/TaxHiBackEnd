namespace TaxHi.Application.Services;

public interface IPickupLimitService
{
    /// <summary>
    /// Null when the vehicle's yard is near enough to the pickup or the drop, or (with <paramref name="pickupDateTime"/>) when the
    /// vehicle is coming from a drop-off near the pickup, as in the listing; otherwise (message, error code).
    /// </summary>
    Task<(string Message, string Code)?> ValidateAsync(
        int vehicleDetailsId, decimal? pickupLatitude, decimal? pickupLongitude, CancellationToken cancellationToken = default,
        decimal? dropLatitude = null, decimal? dropLongitude = null, DateTime? pickupDateTime = null);
}
