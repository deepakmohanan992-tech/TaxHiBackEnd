using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingEmailRepository(IDbConnection connection, IBookingLegRepository? legRepository = null) : IBookingEmailRepository
{
    public async Task<BookingConfirmationEmailDto?> GetConfirmationEmailDetailsAsync(
        long bookingId, long userId, CancellationToken cancellationToken = default)
    {
        // TaxHiBEBookings.BookingId is INT; anything larger cannot exist.
        if (bookingId is <= 0 or > int.MaxValue) return null;

        var command = new CommandDefinition(
            "USP_GetBookingConfirmationEmailDetails",
            new { BookingId = (int)bookingId, UserId = userId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        var details = await connection.QuerySingleOrDefaultAsync<BookingConfirmationEmailDto>(command);

        // MultiCity only: attach the stored legs for the day-wise itinerary. A failure leaves Legs null, and the
        // message falls back to the booking's own pickup / drop fields; other trip types never reach this.
        if (details is not null && legRepository is not null && TripModes.Normalize(details.TripType) == TripModes.MultiCity)
        {
            try
            {
                var legs = await legRepository.GetBookingLegsAsync([bookingId], cancellationToken);
                if (legs.TryGetValue(bookingId, out var booking) && booking.Legs.Count > 0)
                    details.Legs = booking.Legs;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return details;
    }
}
