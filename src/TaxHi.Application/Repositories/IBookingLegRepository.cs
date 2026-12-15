using TaxHi.Application.Models;

namespace TaxHi.Application.Repositories;

public interface IBookingLegRepository
{
    /// <summary>Replaces the ordered legs of a MultiCity booking (idempotent). Legs are numbered from 1 by their position.</summary>
    Task SaveLegsAsync(long bookingId, IReadOnlyList<MultiCityLegDto> legs, CancellationToken cancellationToken = default);
}
