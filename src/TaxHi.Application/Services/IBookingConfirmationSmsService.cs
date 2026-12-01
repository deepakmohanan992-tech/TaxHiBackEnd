using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Services;

public interface IBookingConfirmationSmsService
{
    /// <summary>
    /// Texts the customer that the booking is confirmed. Call it only once a booking has actually become Confirmed.
    /// Never throws: gateway, configuration and data problems are logged and the method returns false.
    /// </summary>
    Task<bool> SendBookingConfirmedAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default);
}
