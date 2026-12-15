using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

/// <summary>Read-only access to TaxhiBEStatesForBookingEngine; its rows are maintained manually in SQL Server.</summary>
public interface IBookingEngineStateRepository
{
    Task<IReadOnlyList<BookingEngineState>> GetByVendorAsync(int vendorId, bool activeOnly, CancellationToken cancellationToken = default);
}
