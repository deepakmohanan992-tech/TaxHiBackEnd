using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Services;

public interface IBookingCancellationSmsService
{
    /// <summary>
    /// Texts the customer that the booking is cancelled. Never throws; returns false when the SMS was skipped
    /// (not configured, no mobile number) or the gateway did not accept it.
    /// </summary>
    Task<bool> SendBookingCancelledAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default);
}
