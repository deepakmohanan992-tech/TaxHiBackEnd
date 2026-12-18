using System.Data;
using Dapper;
using TaxHi.Application.Models;
using TaxHi.Application.Models.Booking;
using TaxHi.Application.Repositories;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Repositories;

public sealed class BookingInvoiceRepository(IDbConnection connection, IBookingLegRepository? legRepository = null) : IBookingInvoiceRepository
{
    // TaxHiBEBookings.BookingId is INT; anything larger cannot exist.
    private static bool FitsInt(long id) => id is > 0 and <= int.MaxValue;

    public async Task<BookingInvoiceDto?> GetInvoiceDataAsync(long bookingId, long userId, CancellationToken cancellationToken = default)
    {
        if (!FitsInt(bookingId)) return null;

        var command = new CommandDefinition(
            "USP_GetBookingInvoiceData",
            new { BookingId = (int)bookingId, UserId = userId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        using var results = await connection.QueryMultipleAsync(command);
        var invoice = await results.ReadSingleOrDefaultAsync<BookingInvoiceDto>();
        if (invoice is null) return null;

        invoice.AddOns = (await results.ReadAsync<BookingInvoiceAddOnDto>()).AsList();
        invoice.Payments = (await results.ReadAsync<BookingInvoicePaymentDto>()).AsList();

        // MultiCity only: the stored legs for the day-wise itinerary. A failure leaves Legs null; the voucher is still produced.
        if (legRepository is not null && TripModes.Normalize(invoice.TripType) == TripModes.MultiCity)
        {
            try
            {
                var legs = await legRepository.GetBookingLegsAsync([bookingId], cancellationToken);
                if (legs.TryGetValue(bookingId, out var booking) && booking.Legs.Count > 0)
                    invoice.Legs = booking.Legs;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        return invoice;
    }

    public async Task<BookingInvoiceFileInfo?> GetInvoiceFileInfoAsync(long bookingId, long userId, CancellationToken cancellationToken = default)
    {
        if (!FitsInt(bookingId)) return null;

        var command = new CommandDefinition(
            "USP_GetBookingInvoiceFile",
            new { BookingId = (int)bookingId, UserId = userId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken);

        return await connection.QuerySingleOrDefaultAsync<BookingInvoiceFileInfo>(command);
    }

    public async Task SaveInvoicePathAsync(long bookingId, string invoiceFilePath, CancellationToken cancellationToken = default)
    {
        await connection.ExecuteInTransactionAsync(transaction =>
            connection.ExecuteAsync(new CommandDefinition(
                "USP_SaveBookingInvoicePath",
                new { BookingId = (int)bookingId, InvoiceFilePath = invoiceFilePath },
                transaction: transaction,
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }
}
