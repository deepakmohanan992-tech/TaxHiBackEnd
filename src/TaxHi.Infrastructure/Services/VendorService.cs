using Microsoft.AspNetCore.Http;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Services;

public sealed class VendorService(ILookupRepository lookupRepository) : IVendorService
{
    public async Task<CommonResponse<VendorDetails>> GetVendorNameAsync(int? vendorId, CancellationToken cancellationToken = default)
    {
        if (vendorId is null)
            return ResponseFactory.Failure<VendorDetails>(StatusCodes.Status400BadRequest, "VendorId is required.", "VENDOR_ID_REQUIRED");
        if (vendorId <= 0)
            return ResponseFactory.Failure<VendorDetails>(StatusCodes.Status400BadRequest, "A valid VendorId is required.", "INVALID_VENDOR_ID");

        // Database errors are not caught here: ExceptionHandlingMiddleware logs them and returns the standard sanitized error.
        var vendor = await lookupRepository.GetVendorNameAsync(vendorId.Value, cancellationToken);
        return vendor is null
            ? ResponseFactory.Failure<VendorDetails>(StatusCodes.Status404NotFound, "Vendor was not found.", "VENDOR_NOT_FOUND")
            : ResponseFactory.Success(vendor, "Vendor retrieved successfully.");
    }
}
