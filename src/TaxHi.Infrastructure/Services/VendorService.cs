using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using TaxHi.Application.Models;
using TaxHi.Application.Repositories;
using TaxHi.Application.Services;
using TaxHi.Infrastructure.Common;
using static TaxHi.Infrastructure.Helpers.SearchHelper;

namespace TaxHi.Infrastructure.Services;

public sealed class VendorService(ILookupRepository lookupRepository, IConfiguration configuration) : IVendorService
{
    /// <summary>Setting holding the folder URL vendor logos are served from, e.g. http://localhost:26224/Uploads/BELogo/.</summary>
    public const string LogoBaseUrlKey = "VendorLogoBaseUrl";

    public async Task<CommonResponse<VendorDetails>> GetVendorAsync(int? vendorId, CancellationToken cancellationToken = default)
    {
        if (vendorId is null)
            return ResponseFactory.Failure<VendorDetails>(StatusCodes.Status400BadRequest, "VendorId is required.", "VENDOR_ID_REQUIRED");
        if (vendorId <= 0)
            return ResponseFactory.Failure<VendorDetails>(StatusCodes.Status400BadRequest, "A valid VendorId is required.", "INVALID_VENDOR_ID");

        // Database errors are not caught here: ExceptionHandlingMiddleware logs them and returns the standard sanitized error.
        var vendor = await lookupRepository.GetVendorAsync(vendorId.Value, cancellationToken);
        if (vendor is null)
            return ResponseFactory.Failure<VendorDetails>(StatusCodes.Status404NotFound, "Vendor was not found.", "VENDOR_NOT_FOUND");

        vendor.VendorLogoUrl = BuildLogoUrl(configuration[LogoBaseUrlKey], vendor.LogFileName);
        return ResponseFactory.Success(vendor, "Vendor retrieved successfully.");
    }

    /// <summary>Base URL + file name; null when there is no file name, or no base URL to make it reachable.</summary>
    public static string? BuildLogoUrl(string? baseUrl, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        if (IsAbsoluteHttpUrl(fileName)) return fileName.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        return CombineUrl(baseUrl, Uri.EscapeDataString(fileName.Trim().TrimStart('/')));
    }
}
