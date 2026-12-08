using TaxHi.Application.Models.Booking;

namespace TaxHi.Application.Repositories;

/// <summary>Local package data of bookings (USP_GetLocalPackageRate / USP_SaveBookingLocalPackage / USP_GetBookingLocalPackages).</summary>
public interface IBookingPackageRepository
{
    /// <summary>Authoritative package and rate for the vendor + vehicle category; the row's Status says whether it can be used.</summary>
    Task<LocalPackageRate?> GetLocalPackageRateAsync(int vendorId, int vehicleCategoryId, int localPackageId, CancellationToken cancellationToken = default);

    /// <summary>Stores the validated package on the booking (idempotent).</summary>
    Task SaveBookingPackageAsync(long bookingId, BookingPackageDto package, CancellationToken cancellationToken = default);

    /// <summary>Packages of the given bookings, by booking id; bookings without a package are absent.</summary>
    Task<IReadOnlyDictionary<long, BookingPackageDto>> GetBookingPackagesAsync(IReadOnlyCollection<long> bookingIds, CancellationToken cancellationToken = default);
}
