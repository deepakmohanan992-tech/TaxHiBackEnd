using Microsoft.AspNetCore.Http;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;

namespace TaxHi.Infrastructure.Services;

public sealed class LocalPackageService(ILookupRepository lookupRepository) : ILocalPackageService
{
    public async Task<CommonResponse<IReadOnlyList<SelectedItems>>> GetLocalPackagesAsync(
        int? vendorId,
        CancellationToken cancellationToken = default)
    {
        if (vendorId is null)
            return ResponseFactory.Failure<IReadOnlyList<SelectedItems>>(StatusCodes.Status400BadRequest, "VendorId is required.", "VENDOR_ID_REQUIRED");
        if (vendorId <= 0)
            return ResponseFactory.Failure<IReadOnlyList<SelectedItems>>(StatusCodes.Status400BadRequest, "A valid VendorId is required.", "INVALID_VENDOR_ID");

        // Database errors are not caught here: ExceptionHandlingMiddleware logs them and returns the standard sanitized error.
        var packages = await lookupRepository.GetLocalPackagesAsync(vendorId.Value, cancellationToken);
        return packages.Count == 0
            ? ResponseFactory.Failure<IReadOnlyList<SelectedItems>>(StatusCodes.Status404NotFound, "No local packages found.", "LOCAL_PACKAGES_NOT_FOUND")
            : ResponseFactory.Success(packages, "Local packages retrieved successfully.");
    }
}
