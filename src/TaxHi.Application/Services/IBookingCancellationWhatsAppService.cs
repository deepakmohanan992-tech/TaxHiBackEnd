using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Services;

public interface IBookingCancellationWhatsAppService
{
    /// <summary>
    /// Sends the "booking cancelled" WhatsApp message to the customer. Never throws; returns false when the message
    /// was skipped (not configured, no mobile number) or the gateway did not accept it.
    /// </summary>
    Task<bool> SendBookingCancelledAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default);
}
