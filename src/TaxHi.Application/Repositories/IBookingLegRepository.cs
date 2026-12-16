using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Repositories;

/// <summary>MultiCity booking data (USP_SaveBookingLegs / USP_GetBookingLegs, database/MultiCityBooking.sql).</summary>
public interface IBookingLegRepository
{
    /// <summary>
    /// Replaces the ordered legs of a MultiCity booking and its km / yard summary (idempotent). Legs are numbered from 1 by
    /// their position. <paramref name="summary"/> carries the km the fare was calculated on; its Legs are ignored.
    /// </summary>
    Task SaveLegsAsync(long bookingId, IReadOnlyList<MultiCityLegDto> legs, MultiCityBookingDto? summary = null, CancellationToken cancellationToken = default);

    /// <summary>The MultiCity details of the given bookings, by booking id; bookings without legs are absent.</summary>
    Task<IReadOnlyDictionary<long, MultiCityBookingDto>> GetBookingLegsAsync(IReadOnlyCollection<long> bookingIds, CancellationToken cancellationToken = default);
}
