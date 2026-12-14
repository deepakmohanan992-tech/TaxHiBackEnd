using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Services;

public interface IVendorBookingWhatsAppService
{
    /// <summary>
    /// Sends the vendor the "new booking confirmed" WhatsApp template message. Call it only once a booking has actually become Confirmed.
    /// Never throws: gateway, configuration and data problems are logged and the method returns false.
    /// </summary>
    Task<bool> SendBookingConfirmedAsync(BookingConfirmationEmailDto booking, CancellationToken cancellationToken = default);
}
