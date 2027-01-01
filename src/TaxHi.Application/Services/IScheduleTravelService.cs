using TaxHi.Application.Models;

namespace TaxHi.Application.Services;

public interface IScheduleTravelService
{
    /// <summary>
    /// Measures the drives between the trip and each vehicle's previous / next trip. Null when there is nothing to check
    /// with (no pickup time, or ScheduleAvailability.sql is not deployed), so the procedures are called as before.
    /// A drive that cannot be measured is left out and the procedures then do not assume a duration.
    /// </summary>
    Task<ScheduleCheck?> CheckAsync(ScheduleQuery trip, CancellationToken cancellationToken = default);
}
